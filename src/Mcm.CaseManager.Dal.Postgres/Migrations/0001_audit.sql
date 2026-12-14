-- Audit schema (requirements AUD-1 to AUD-3, data-model.md "Audit").
--
-- Owned by mcm_audit, a role nobody logs in as. The application's runtime login (mcm_app) can
-- read the logs and call audit.write_access(); it can't insert, update or delete audit rows, and
-- it can't alter the schema. Every write to an application table is recorded by a trigger that
-- calls audit.log_change(), whatever made the change.

CREATE SCHEMA audit AUTHORIZATION mcm_audit;
REVOKE ALL ON SCHEMA audit FROM PUBLIC;
GRANT USAGE ON SCHEMA audit TO mcm_owner, mcm_app;

SET ROLE mcm_audit;

-- One row per hash chain. Entries are written under a row lock on their chain's head, so each
-- chain is strictly ordered and has no gaps (AUD-3). The lock is held until the transaction
-- ends, so writes are serialized; fine at MCM's size. Lock order is change, then access.
CREATE TABLE audit.chain_head (
    chain     text PRIMARY KEY CHECK (chain IN ('change', 'access')),
    last_id   bigint NOT NULL,
    last_hash bytea  NOT NULL
);
INSERT INTO audit.chain_head (chain, last_id, last_hash) VALUES
    ('change', 0, sha256(''::bytea)),
    ('access', 0, sha256(''::bytea));

CREATE TABLE audit.change_log (
    id          bigint PRIMARY KEY,
    at          timestamptz NOT NULL,
    txid        bigint      NOT NULL,
    table_name  text        NOT NULL,
    record_id   uuid,
    operation   text        NOT NULL CHECK (operation IN ('insert', 'update', 'delete')),
    user_id     uuid,
    db_login    text        NOT NULL,
    request_id  uuid,
    old_values  jsonb,
    new_values  jsonb,
    prev_hash   bytea       NOT NULL,
    hash        bytea       NOT NULL
);
CREATE INDEX change_log_record_idx ON audit.change_log (table_name, record_id);
CREATE INDEX change_log_user_idx ON audit.change_log (user_id, at);
CREATE INDEX change_log_request_idx ON audit.change_log (request_id);

CREATE TABLE audit.access_log (
    id           bigint PRIMARY KEY,
    at           timestamptz NOT NULL,
    user_id      uuid,
    request_id   uuid,
    session_id   text,
    action       text NOT NULL CHECK (action IN (
                     'view', 'view-file', 'download', 'search', 'case-lookup', 'report',
                     'export', 'sign-in', 'sign-out', 'session-timeout', 'access-denied')),
    record_type  text,
    record_ids   uuid[],
    case_id      uuid,
    detail       text,
    prev_hash    bytea NOT NULL,
    hash         bytea NOT NULL
);
CREATE INDEX access_log_user_idx ON audit.access_log (user_id, at);
CREATE INDEX access_log_case_idx ON audit.access_log (case_id, at);
CREATE INDEX access_log_session_idx ON audit.access_log (session_id);

-- The exact text each hash covers. Timestamps are hashed as microseconds since the epoch, so
-- the hash doesn't depend on the session's time zone or date style.
CREATE FUNCTION audit.change_content(
    p_id bigint, p_at timestamptz, p_txid bigint, p_table text, p_record uuid, p_operation text,
    p_user uuid, p_login text, p_request uuid, p_old jsonb, p_new jsonb)
RETURNS text
LANGUAGE sql IMMUTABLE
SET search_path = pg_catalog
AS $$
    SELECT concat_ws(E'\x1f',
        p_id::text,
        (extract(epoch FROM p_at) * 1000000)::bigint::text,
        p_txid::text, p_table, coalesce(p_record::text, ''), p_operation,
        coalesce(p_user::text, ''), p_login, coalesce(p_request::text, ''),
        coalesce(p_old::text, ''), coalesce(p_new::text, ''))
$$;

CREATE FUNCTION audit.access_content(
    p_id bigint, p_at timestamptz, p_user uuid, p_request uuid, p_session text, p_action text,
    p_record_type text, p_record_ids uuid[], p_case uuid, p_detail text)
RETURNS text
LANGUAGE sql IMMUTABLE
SET search_path = pg_catalog
AS $$
    SELECT concat_ws(E'\x1f',
        p_id::text,
        (extract(epoch FROM p_at) * 1000000)::bigint::text,
        coalesce(p_user::text, ''), coalesce(p_request::text, ''), coalesce(p_session, ''),
        p_action, coalesce(p_record_type, ''), coalesce(p_record_ids::text, ''),
        coalesce(p_case::text, ''), coalesce(p_detail, ''))
$$;

-- Trigger function for every application table. Trigger arguments, if any, name columns whose
-- values are never copied into the log (for example file bytes or key material); the entry
-- records only that they were present.
CREATE FUNCTION audit.log_change()
RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    v_old     jsonb;
    v_new     jsonb;
    v_full    jsonb;
    v_record  uuid;
    v_col     text;
    v_head    audit.chain_head;
    v_id      bigint;
    v_at      timestamptz := clock_timestamp();
    v_txid    bigint := txid_current();
    v_user    uuid := nullif(current_setting('app.user_id', true), '')::uuid;
    v_request uuid := nullif(current_setting('app.request_id', true), '')::uuid;
    v_login   text := session_user;
    v_table   text := TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME;
    v_op      text := lower(TG_OP);
    v_hash    bytea;
BEGIN
    IF TG_OP IN ('UPDATE', 'DELETE') THEN
        v_old := to_jsonb(OLD);
    END IF;
    IF TG_OP IN ('INSERT', 'UPDATE') THEN
        v_new := to_jsonb(NEW);
    END IF;
    v_full := coalesce(v_new, v_old);
    v_record := (v_full ->> 'id')::uuid;

    FOREACH v_col IN ARRAY coalesce(TG_ARGV::text[], '{}'::text[]) LOOP
        IF v_old IS NOT NULL AND v_old ? v_col THEN
            v_old := jsonb_set(v_old, ARRAY[v_col], to_jsonb('(not logged)'::text));
        END IF;
        IF v_new IS NOT NULL AND v_new ? v_col THEN
            v_new := jsonb_set(v_new, ARRAY[v_col],
                CASE WHEN TG_OP = 'UPDATE' AND (to_jsonb(OLD) -> v_col) IS NOT DISTINCT FROM (to_jsonb(NEW) -> v_col)
                     THEN to_jsonb('(not logged)'::text)
                     ELSE to_jsonb('(changed, not logged)'::text) END);
        END IF;
    END LOOP;

    IF TG_OP = 'UPDATE' THEN
        -- Keep only the columns that changed.
        SELECT jsonb_object_agg(n.key, n.value) INTO v_new
          FROM jsonb_each(to_jsonb(NEW)) AS n
         WHERE (to_jsonb(OLD) -> n.key) IS DISTINCT FROM n.value;
        IF v_new IS NULL THEN
            RETURN NULL;  -- nothing changed
        END IF;
        SELECT jsonb_object_agg(o.key, o.value) INTO v_old
          FROM jsonb_each(to_jsonb(OLD)) AS o
         WHERE v_new ? o.key;
        FOREACH v_col IN ARRAY coalesce(TG_ARGV::text[], '{}'::text[]) LOOP
            IF v_new ? v_col THEN
                v_new := jsonb_set(v_new, ARRAY[v_col], to_jsonb('(changed, not logged)'::text));
                v_old := jsonb_set(v_old, ARRAY[v_col], to_jsonb('(not logged)'::text));
            END IF;
        END LOOP;
    END IF;

    SELECT * INTO v_head FROM audit.chain_head WHERE chain = 'change' FOR UPDATE;
    v_id := v_head.last_id + 1;
    v_hash := sha256(v_head.last_hash || convert_to(audit.change_content(
        v_id, v_at, v_txid, v_table, v_record, v_op, v_user, v_login, v_request, v_old, v_new), 'UTF8'));

    INSERT INTO audit.change_log (id, at, txid, table_name, record_id, operation, user_id,
                                  db_login, request_id, old_values, new_values, prev_hash, hash)
    VALUES (v_id, v_at, v_txid, v_table, v_record, v_op, v_user,
            v_login, v_request, v_old, v_new, v_head.last_hash, v_hash);
    UPDATE audit.chain_head SET last_id = v_id, last_hash = v_hash WHERE chain = 'change';

    RETURN NULL;
END
$$;

CREATE FUNCTION audit.block_truncate()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    RAISE EXCEPTION 'TRUNCATE is not allowed on %.%: every removal must pass through the change log',
        TG_TABLE_SCHEMA, TG_TABLE_NAME;
END
$$;

-- Written by the application (AUD-2): one entry per meaningful action.
CREATE FUNCTION audit.write_access(
    p_user uuid, p_request uuid, p_session text, p_action text,
    p_record_type text, p_record_ids uuid[], p_case uuid, p_detail text)
RETURNS bigint
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    v_head audit.chain_head;
    v_id   bigint;
    v_at   timestamptz := clock_timestamp();
    v_hash bytea;
BEGIN
    -- Lock order: always the change head before the access head. A transaction that writes rows
    -- after writing an access entry (or the other way round) then can't deadlock with another.
    PERFORM 1 FROM audit.chain_head WHERE chain = 'change' FOR UPDATE;
    SELECT * INTO v_head FROM audit.chain_head WHERE chain = 'access' FOR UPDATE;
    v_id := v_head.last_id + 1;
    v_hash := sha256(v_head.last_hash || convert_to(audit.access_content(
        v_id, v_at, p_user, p_request, p_session, p_action, p_record_type, p_record_ids,
        p_case, p_detail), 'UTF8'));
    INSERT INTO audit.access_log (id, at, user_id, request_id, session_id, action, record_type,
                                  record_ids, case_id, detail, prev_hash, hash)
    VALUES (v_id, v_at, p_user, p_request, p_session, p_action, p_record_type,
            p_record_ids, p_case, p_detail, v_head.last_hash, v_hash);
    UPDATE audit.chain_head SET last_id = v_id, last_hash = v_hash WHERE chain = 'access';
    RETURN v_id;
END
$$;

-- Walks a chain and reports the first entry whose hash or link doesn't match (AUD-3).
-- Returns one row; first_broken_id and problem are null when the chain is intact.
CREATE FUNCTION audit.verify_chain(p_chain text)
RETURNS TABLE (entries_checked bigint, first_broken_id bigint, problem text)
LANGUAGE plpgsql
STABLE
SET search_path = pg_catalog
AS $$
DECLARE
    v_prev    bytea := sha256(''::bytea);
    v_expect  bigint := 1;
    v_count   bigint := 0;
    v_hash    bytea;
    c         record;
    a         record;
BEGIN
    IF p_chain = 'change' THEN
        FOR c IN SELECT * FROM audit.change_log ORDER BY id LOOP
            v_count := v_count + 1;
            IF c.id <> v_expect THEN
                RETURN QUERY SELECT v_count, c.id, 'missing entry before this one'; RETURN;
            END IF;
            IF c.prev_hash <> v_prev THEN
                RETURN QUERY SELECT v_count, c.id, 'link to the previous entry is broken'; RETURN;
            END IF;
            v_hash := sha256(v_prev || convert_to(audit.change_content(
                c.id, c.at, c.txid, c.table_name, c.record_id, c.operation, c.user_id,
                c.db_login, c.request_id, c.old_values, c.new_values), 'UTF8'));
            IF c.hash <> v_hash THEN
                RETURN QUERY SELECT v_count, c.id, 'entry content does not match its hash'; RETURN;
            END IF;
            v_prev := c.hash;
            v_expect := v_expect + 1;
        END LOOP;
    ELSIF p_chain = 'access' THEN
        FOR a IN SELECT * FROM audit.access_log ORDER BY id LOOP
            v_count := v_count + 1;
            IF a.id <> v_expect THEN
                RETURN QUERY SELECT v_count, a.id, 'missing entry before this one'; RETURN;
            END IF;
            IF a.prev_hash <> v_prev THEN
                RETURN QUERY SELECT v_count, a.id, 'link to the previous entry is broken'; RETURN;
            END IF;
            v_hash := sha256(v_prev || convert_to(audit.access_content(
                a.id, a.at, a.user_id, a.request_id, a.session_id, a.action, a.record_type,
                a.record_ids, a.case_id, a.detail), 'UTF8'));
            IF a.hash <> v_hash THEN
                RETURN QUERY SELECT v_count, a.id, 'entry content does not match its hash'; RETURN;
            END IF;
            v_prev := a.hash;
            v_expect := v_expect + 1;
        END LOOP;
    ELSE
        RAISE EXCEPTION 'unknown chain %', p_chain;
    END IF;

    -- The newest entries may have been removed: the head must match the last entry.
    IF EXISTS (SELECT 1 FROM audit.chain_head h
                WHERE h.chain = p_chain AND (h.last_id <> v_expect - 1 OR h.last_hash <> v_prev)) THEN
        RETURN QUERY SELECT v_count, v_expect, 'entries are missing at the end of the chain';
        RETURN;
    END IF;

    RETURN QUERY SELECT v_count, NULL::bigint, NULL::text;  -- intact
END
$$;

-- Adds the change-log and truncate-blocking triggers to a table. Every migration that creates an
-- application table calls this; a test fails if any table lacks them. Extra arguments name
-- columns whose values are never copied into the log.
CREATE FUNCTION audit.enable_change_log(p_table regclass, VARIADIC p_exclude text[] DEFAULT '{}')
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_args text := '';
BEGIN
    IF cardinality(p_exclude) > 0 THEN
        SELECT string_agg(quote_literal(x), ', ') INTO v_args FROM unnest(p_exclude) AS x;
    END IF;
    EXECUTE format('CREATE TRIGGER zz_audit_change AFTER INSERT OR UPDATE OR DELETE ON %s '
                   'FOR EACH ROW EXECUTE FUNCTION audit.log_change(%s)', p_table, v_args);
    EXECUTE format('CREATE TRIGGER zz_audit_no_truncate BEFORE TRUNCATE ON %s '
                   'FOR EACH STATEMENT EXECUTE FUNCTION audit.block_truncate()', p_table);
END
$$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA audit FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.log_change() TO mcm_owner;
GRANT EXECUTE ON FUNCTION audit.block_truncate() TO mcm_owner;
GRANT EXECUTE ON FUNCTION audit.enable_change_log(regclass, text[]) TO mcm_owner;
GRANT EXECUTE ON FUNCTION audit.write_access(uuid, uuid, text, text, text, uuid[], uuid, text) TO mcm_app;
GRANT EXECUTE ON FUNCTION audit.verify_chain(text) TO mcm_app;
GRANT EXECUTE ON FUNCTION audit.change_content(bigint, timestamptz, bigint, text, uuid, text, uuid, text, uuid, jsonb, jsonb) TO mcm_app;
GRANT EXECUTE ON FUNCTION audit.access_content(bigint, timestamptz, uuid, uuid, text, text, text, uuid[], uuid, text) TO mcm_app;
GRANT SELECT ON audit.change_log, audit.access_log, audit.chain_head TO mcm_app;

RESET ROLE;
