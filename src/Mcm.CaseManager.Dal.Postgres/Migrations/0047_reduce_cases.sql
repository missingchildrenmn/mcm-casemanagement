-- Destruction (RET-3, RET-5, RET-7, RET-8, AUD-7): a Director reduces closed cases past their
-- retention period to statistics. In one transaction, mcm.reduce_cases checks each case again
-- (closed, due, not held, visible to the Director), writes its statistics record, destroys the
-- case and everything that is only its (inquiries, people, files), and purges the change log's
-- copies of what was destroyed. The application login can't write the audit schema or
-- mcm.destruction: the purge runs with its owner's rights, only through mcm.reduce_cases, and only
-- in a transaction that changed nothing before recording the destruction, so it can't be used to
-- purge anything else.

-- What was destroyed, when and by whom: no content, and no id of what was destroyed.
CREATE TABLE mcm.destruction (
    id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    record_kind  text NOT NULL CHECK (record_kind IN ('case', 'inquiry', 'tip', 'screening', 'reference', 'incident', 'training')),
    action       text NOT NULL CHECK (action IN ('destroy', 'statistics')),
    records      integer NOT NULL CHECK (records > 0),
    approved_by  uuid NOT NULL REFERENCES mcm.app_user (id),
    approved_at  timestamptz NOT NULL DEFAULT now(),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid
);
SELECT mcm.enable_standard_triggers('mcm.destruction');
REVOKE INSERT, UPDATE, DELETE ON mcm.destruction FROM mcm_app;

-- A released hold on a record that has been destroyed goes with it; any other hold stays.
CREATE OR REPLACE FUNCTION mcm.legal_hold_keep()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.released_at IS NOT NULL
           AND NOT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = OLD.record_id)
           AND NOT EXISTS (SELECT 1 FROM mcm.inquiry WHERE id = OLD.record_id)
           AND NOT EXISTS (SELECT 1 FROM mcm.person_screening WHERE id = OLD.record_id)
           AND NOT EXISTS (SELECT 1 FROM mcm.person_reference WHERE id = OLD.record_id)
           AND NOT EXISTS (SELECT 1 FROM mcm.person_incident WHERE id = OLD.record_id)
           AND NOT EXISTS (SELECT 1 FROM mcm.person_training WHERE id = OLD.record_id) THEN
            RETURN OLD;
        END IF;
        RAISE EXCEPTION 'A legal hold is never deleted; release it.' USING ERRCODE = 'check_violation';
    END IF;
    IF OLD.released_at IS NOT NULL
       OR (NEW.released_at IS NULL AND (NEW.released_by, NEW.release_reason) IS DISTINCT FROM (OLD.released_by, OLD.release_reason))
       OR (NEW.record_kind, NEW.record_id, NEW.reason, NEW.placed_by, NEW.placed_at)
          IS DISTINCT FROM (OLD.record_kind, OLD.record_id, OLD.reason, OLD.placed_by, OLD.placed_at) THEN
        RAISE EXCEPTION 'A legal hold only changes when it is released, once.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
REVOKE DELETE ON mcm.legal_hold FROM mcm_app;

-- Whether a person is still linked to a record that is kept (RET-8): anything but their own
-- details (names, languages, contact methods, vehicles, relationships, possible duplicates, merges
-- and files about them). With p_case, as if that case and what goes with it were already gone
-- (for the review); without, as things are.
CREATE FUNCTION mcm.person_is_kept(p_person uuid, p_case uuid DEFAULT NULL)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH gone AS (SELECT x AS id FROM mcm.case_inquiries(p_case) x WHERE p_case IS NOT NULL)
    SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.inquiry WHERE caller_person_id = p_person AND id NOT IN (SELECT id FROM gone))
        OR EXISTS (SELECT 1 FROM mcm.inquiry_help_request WHERE subject_person_id = p_person AND inquiry_id NOT IN (SELECT id FROM gone))
        OR EXISTS (SELECT 1 FROM mcm.activity WHERE (agency_person_id = p_person OR interpreter_person_id = p_person)
                      AND (p_case IS NULL OR case_id IS DISTINCT FROM p_case) AND (inquiry_id IS NULL OR inquiry_id NOT IN (SELECT id FROM gone)))
        OR EXISTS (SELECT 1 FROM mcm.task WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_affiliation WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_skill WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_training WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_screening WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_reference WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_incident WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.person_milestone WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.case_participant WHERE person_id = p_person AND case_id IS DISTINCT FROM p_case)
        OR EXISTS (SELECT 1 FROM mcm.missing_person_profile WHERE person_id = p_person AND case_id IS DISTINCT FROM p_case)
        OR EXISTS (SELECT 1 FROM mcm.consent WHERE (signed_by_person_id = p_person OR subject_person_id = p_person)
                      AND case_id IS DISTINCT FROM p_case)
        OR EXISTS (SELECT 1 FROM mcm.person_organization WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.professional_note WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.referral WHERE contact_person_id = p_person
                      AND (p_case IS NULL OR case_id IS DISTINCT FROM p_case) AND (inquiry_id IS NULL OR inquiry_id NOT IN (SELECT id FROM gone)))
        OR EXISTS (SELECT 1 FROM mcm.pep WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_request WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_link WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_record WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_record_person WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_note WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_summary WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_highlight WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.time_entry WHERE person_id = p_person)
$$;

-- The people a case names, who go with it unless a kept record links them (RET-8).
CREATE FUNCTION mcm.case_people(p_case uuid)
RETURNS SETOF uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH inq AS (SELECT x AS id FROM mcm.case_inquiries(p_case) x)
    SELECT DISTINCT y.x FROM (
        SELECT person_id AS x FROM mcm.case_participant WHERE case_id = p_case
        UNION SELECT person_id FROM mcm.missing_person_profile WHERE case_id = p_case
        UNION SELECT signed_by_person_id FROM mcm.consent WHERE case_id = p_case
        UNION SELECT subject_person_id FROM mcm.consent WHERE case_id = p_case
        UNION SELECT contact_person_id FROM mcm.referral WHERE case_id = p_case OR inquiry_id IN (SELECT id FROM inq)
        UNION SELECT agency_person_id FROM mcm.activity WHERE case_id = p_case OR inquiry_id IN (SELECT id FROM inq)
        UNION SELECT interpreter_person_id FROM mcm.activity WHERE case_id = p_case OR inquiry_id IN (SELECT id FROM inq)
        UNION SELECT caller_person_id FROM mcm.inquiry WHERE id IN (SELECT id FROM inq)
        UNION SELECT subject_person_id FROM mcm.inquiry_help_request WHERE inquiry_id IN (SELECT id FROM inq)) y
     WHERE y.x IS NOT NULL
$$;

-- RET-5, for the review: how many of a case's files stay when it is reduced, because a record
-- that is kept (another case, an inquiry or a person not going with it) links them too.
CREATE FUNCTION mcm.case_files_kept(p_case uuid)
RETURNS integer
LANGUAGE sql STABLE
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
    WITH inq AS (SELECT x AS id FROM mcm.case_inquiries(p_case) x),
    owned AS (SELECT id FROM mcm.consent WHERE case_id = p_case
              UNION SELECT id FROM mcm.publicity WHERE case_id = p_case
              UNION SELECT id FROM mcm.background_finding WHERE case_id = p_case),
    -- As mcm.destroy_unlinked_people: the case's people and duplicates merged into them.
    gone_people AS (SELECT y.x AS id FROM (SELECT x FROM mcm.case_people(p_case) x
                                           UNION SELECT p.id FROM mcm.person p
                                            WHERE p.merged_into IN (SELECT mcm.case_people(p_case))) y
                     WHERE NOT mcm.person_is_kept(y.x, p_case)),
    gone_links AS (
        SELECT l.id, l.document_id FROM mcm.document_link l
         WHERE l.case_id = p_case OR l.inquiry_id IN (SELECT id FROM inq)
            OR l.team_record_id IN (SELECT id FROM owned) OR l.person_id IN (SELECT id FROM gone_people))
    SELECT count(DISTINCT g.document_id)::int FROM gone_links g
     WHERE EXISTS (SELECT 1 FROM mcm.document_link o WHERE o.document_id = g.document_id AND o.id NOT IN (SELECT id FROM gone_links))
$$;
REVOKE ALL ON FUNCTION mcm.case_files_kept(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION mcm.case_files_kept(uuid) TO mcm_app;
-- RET-5: destroys the files among p_docs that no kept record links to any more (metadata and bytes).
CREATE FUNCTION mcm.destroy_unlinked_documents(p_docs uuid[])
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    DELETE FROM mcm.document_chunk c
     WHERE c.document_id = ANY(p_docs) AND NOT EXISTS (SELECT 1 FROM mcm.document_link l WHERE l.document_id = c.document_id);
    DELETE FROM mcm.document d
     WHERE d.id = ANY(p_docs) AND NOT EXISTS (SELECT 1 FROM mcm.document_link l WHERE l.document_id = d.id);
END
$$;

-- RET-8: destroys the people among p_people (and duplicates merged into them) that no kept record
-- links to, with their own details and the files only about them.
CREATE FUNCTION mcm.destroy_unlinked_people(p_people uuid[])
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_all  uuid[];
    v_gone uuid[];
    v_docs uuid[];
BEGIN
    v_all := ARRAY(SELECT DISTINCT x FROM (
                SELECT unnest(p_people) AS x
                UNION SELECT p.id FROM mcm.person p WHERE p.merged_into = ANY(p_people)) y WHERE x IS NOT NULL);
    v_gone := ARRAY(SELECT x FROM unnest(v_all) x WHERE NOT mcm.person_is_kept(x));
    IF cardinality(v_gone) = 0 THEN
        RETURN;
    END IF;
    v_docs := ARRAY(SELECT DISTINCT document_id FROM mcm.document_link WHERE person_id = ANY(v_gone));
    DELETE FROM mcm.document_link WHERE person_id = ANY(v_gone);
    DELETE FROM mcm.person_alias WHERE person_id = ANY(v_gone);
    DELETE FROM mcm.person_language WHERE person_id = ANY(v_gone);
    DELETE FROM mcm.contact_method WHERE person_id = ANY(v_gone);
    DELETE FROM mcm.person_vehicle WHERE person_id = ANY(v_gone);
    DELETE FROM mcm.person_relationship WHERE person_a_id = ANY(v_gone) OR person_b_id = ANY(v_gone);
    DELETE FROM mcm.person_merge WHERE kept_person_id = ANY(v_gone) OR merged_person_id = ANY(v_gone)
        OR match_candidate_id IN (SELECT id FROM mcm.match_candidate WHERE person_a = ANY(v_gone) OR person_b = ANY(v_gone));
    DELETE FROM mcm.match_candidate WHERE person_a = ANY(v_gone) OR person_b = ANY(v_gone);
    -- A kept duplicate no longer points at a destroyed person.
    UPDATE mcm.person SET merged_into = NULL WHERE merged_into = ANY(v_gone) AND NOT (id = ANY(v_gone));
    UPDATE mcm.person SET merged_into = NULL WHERE id = ANY(v_gone) AND merged_into IS NOT NULL;
    DELETE FROM mcm.person WHERE id = ANY(v_gone);
    PERFORM mcm.destroy_unlinked_documents(v_docs);
END
$$;

-- Destroys a case and everything that is only its: the inquiries that go with it
-- (mcm.case_inquiries), their intakes, activities, referrals, tasks, the case's participants'
-- details on it, consent forms, publicity, findings, tags and history, the files linked only to
-- them (RET-5), and the people no kept record links to (RET-8). Kept, with the case's link
-- removed: team members' time entries (their notes cleared) and incidents, tips attached to
-- another case, related inquiries. The caller checks the case may be destroyed and writes its
-- statistics record first.
CREATE FUNCTION mcm.destroy_case_records(p_case uuid)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_inq    uuid[] := ARRAY(SELECT mcm.case_inquiries(p_case));
    v_people uuid[];
    v_docs   uuid[];
    v_owned  uuid[];
BEGIN
    v_people := ARRAY(SELECT mcm.case_people(p_case));

    -- Files linked to what is destroyed, including the case's consent forms, publicity and findings.
    v_owned := ARRAY(SELECT id FROM mcm.consent WHERE case_id = p_case
                     UNION SELECT id FROM mcm.publicity WHERE case_id = p_case
                     UNION SELECT id FROM mcm.background_finding WHERE case_id = p_case);
    v_docs := ARRAY(SELECT DISTINCT document_id FROM mcm.document_link
                     WHERE case_id = p_case OR inquiry_id = ANY(v_inq)
                        OR (team_kind IN ('consent', 'publicity', 'finding') AND team_record_id = ANY(v_owned)));
    DELETE FROM mcm.document_link
     WHERE case_id = p_case OR inquiry_id = ANY(v_inq)
        OR (team_kind IN ('consent', 'publicity', 'finding') AND team_record_id = ANY(v_owned));

    DELETE FROM mcm.task WHERE case_id = p_case OR inquiry_id = ANY(v_inq);
    -- Volunteer hours stay with the team member (VOL), without the case or its notes.
    UPDATE mcm.time_entry SET activity_id = NULL, note = NULL
     WHERE activity_id IN (SELECT id FROM mcm.activity WHERE case_id = p_case OR inquiry_id = ANY(v_inq));
    UPDATE mcm.time_entry SET case_id = NULL, note = NULL WHERE case_id = p_case;
    DELETE FROM mcm.activity WHERE case_id = p_case OR inquiry_id = ANY(v_inq);
    DELETE FROM mcm.referral_status_history
     WHERE referral_id IN (SELECT id FROM mcm.referral WHERE case_id = p_case OR inquiry_id = ANY(v_inq));
    DELETE FROM mcm.referral WHERE case_id = p_case OR inquiry_id = ANY(v_inq);
    DELETE FROM mcm.consent_covered_service WHERE consent_id IN (SELECT id FROM mcm.consent WHERE case_id = p_case);
    DELETE FROM mcm.consent WHERE case_id = p_case;
    DELETE FROM mcm.publicity WHERE case_id = p_case;
    DELETE FROM mcm.background_finding WHERE case_id = p_case;
    DELETE FROM mcm.external_reference WHERE case_id = p_case;
    DELETE FROM mcm.missing_person_profile WHERE case_id = p_case;
    DELETE FROM mcm.case_category_change WHERE case_id = p_case;
    DELETE FROM mcm.case_tag WHERE case_id = p_case;
    DELETE FROM mcm.case_closure_request WHERE case_id = p_case;
    DELETE FROM mcm.case_status_history WHERE case_id = p_case;
    DELETE FROM mcm.case_participant WHERE case_id = p_case;
    DELETE FROM mcm.case_assignment WHERE case_id = p_case;
    DELETE FROM mcm.related_case WHERE case_a = p_case OR case_b = p_case;
    DELETE FROM mcm.pep_request WHERE case_id = p_case;
    DELETE FROM mcm.pep_link WHERE case_id = p_case OR inquiry_id = ANY(v_inq);
    -- A link to a kept case made through a destroyed tip (PEP-5) stays, without the tip.
    UPDATE mcm.pep_link SET via_inquiry_id = NULL WHERE via_inquiry_id = ANY(v_inq);
    -- A team member's incident linked to the case stays, as a team record (TEAM-27).
    UPDATE mcm.person_incident SET case_id = NULL WHERE case_id = p_case;
    DELETE FROM mcm.tip_case WHERE case_id = p_case OR inquiry_id = ANY(v_inq);
    DELETE FROM mcm.intake WHERE case_id = p_case OR inquiry_id = ANY(v_inq);
    DELETE FROM mcm.alert WHERE record_id = p_case OR record_id = ANY(v_inq);

    UPDATE mcm.inquiry SET related_inquiry_id = NULL WHERE related_inquiry_id = ANY(v_inq);
    DELETE FROM mcm.inquiry_status_history WHERE inquiry_id = ANY(v_inq);
    DELETE FROM mcm.inquiry_help_request WHERE inquiry_id = ANY(v_inq);
    DELETE FROM mcm.inquiry_tip WHERE inquiry_id = ANY(v_inq);
    DELETE FROM mcm.inquiry WHERE id = ANY(v_inq);
    DELETE FROM mcm.case_file WHERE id = p_case;
    DELETE FROM mcm.legal_hold WHERE record_id = p_case OR record_id = ANY(v_inq);

    PERFORM mcm.destroy_unlinked_documents(v_docs);
    PERFORM mcm.destroy_unlinked_people(v_people);
END
$$;

REVOKE ALL ON FUNCTION mcm.person_is_kept(uuid, uuid) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.case_people(uuid) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.destroy_unlinked_documents(uuid[]) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.destroy_unlinked_people(uuid[]) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.destroy_case_records(uuid) FROM PUBLIC, mcm_app;

-- AUD-7, RET-3: purges the change log's copies of what this transaction destroyed. Every entry of
-- a row deleted in this transaction keeps its table, row id, operation, time and who, with its
-- values replaced by a marker; a field a kept row had cleared in this transaction is replaced in
-- that row's history. A search or case lookup that found a destroyed record loses what it
-- searched for. Rows deleted earlier that named a destroyed row lose their history too. The chains are checked first, so a purge never hides tampering, and their hashes
-- are then recomputed from the first entry changed (AUD-3). Runs only in a transaction that
-- recorded a destruction, and only for mcm_owner's procedures.
SET ROLE mcm_audit;

-- A destruction finds its own entries by transaction.
CREATE INDEX change_log_txid_idx ON audit.change_log (txid);

CREATE FUNCTION audit.purge_destroyed()
RETURNS integer
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    v_tx      bigint := txid_current();
    v_marker  jsonb := '{"destroyed": true}';
    v_first   bigint;
    v_first_a bigint;
    v_n       integer := 0;
    v_m       integer;
    v_prev    bytea;
    v_hash    bytea;
    v_ids     uuid[];
    v_more    uuid[];
    v_earlier uuid[];
    r         record;
    e_c       record;
    e_a       record;
BEGIN
    -- The first change in this transaction must be the recorded destruction: nothing changed
    -- before it can be swept into the purge.
    IF (SELECT table_name || ':' || operation FROM audit.change_log WHERE txid = v_tx ORDER BY id LIMIT 1)
       IS DISTINCT FROM 'mcm.destruction:insert' THEN
        RAISE EXCEPTION 'The change log is purged only for a recorded destruction (RET-3).' USING ERRCODE = 'MM001';
    END IF;
    -- Lock order: change, then access.
    PERFORM 1 FROM audit.chain_head WHERE chain = 'change' FOR UPDATE;
    PERFORM 1 FROM audit.chain_head WHERE chain = 'access' FOR UPDATE;
    IF EXISTS (SELECT 1 FROM audit.verify_chain('change') WHERE first_broken_id IS NOT NULL)
       OR EXISTS (SELECT 1 FROM audit.verify_chain('access') WHERE first_broken_id IS NOT NULL) THEN
        RAISE EXCEPTION 'An audit chain is broken; nothing is destroyed until it has been looked into (AUD-3).' USING ERRCODE = 'MM001';
    END IF;

    -- The rows deleted in this transaction, and rows deleted before that named one of them (a
    -- participant taken off the case, an old phone number of a destroyed person), a few levels
    -- deep: their whole history goes.
    v_ids := ARRAY(SELECT DISTINCT record_id FROM audit.change_log
                    WHERE txid = v_tx AND operation = 'delete' AND record_id IS NOT NULL);
    -- Candidates: rows deleted before this transaction (one pass over the log).
    v_earlier := ARRAY(SELECT DISTINCT record_id FROM audit.change_log
                        WHERE operation = 'delete' AND txid <> v_tx AND record_id IS NOT NULL);
    FOR i IN 1..5 LOOP
        v_more := ARRAY(
            SELECT DISTINCT c.record_id FROM audit.change_log c
             WHERE c.record_id = ANY(v_earlier) AND NOT (c.record_id = ANY(v_ids))
               AND EXISTS (SELECT 1 FROM jsonb_each_text(coalesce(c.old_values, '{}') || coalesce(c.new_values, '{}')) e
                            WHERE e.value = ANY(v_ids::text[])));
        EXIT WHEN cardinality(v_more) = 0;
        v_ids := v_ids || v_more;
    END LOOP;
    WITH u AS (
        UPDATE audit.change_log c
           SET old_values = CASE WHEN c.old_values IS NULL THEN NULL ELSE v_marker END,
               new_values = CASE WHEN c.new_values IS NULL THEN NULL ELSE v_marker END
         WHERE c.record_id = ANY(v_ids)
           AND (c.old_values IS DISTINCT FROM v_marker OR c.new_values IS DISTINCT FROM v_marker)
        RETURNING c.id
    )
    SELECT min(id), count(*) INTO v_first, v_n FROM u;

    -- Fields a kept row had cleared in this transaction: gone from its history too.
    FOR r IN
        SELECT c.table_name, c.record_id, array_agg(DISTINCT e.key) AS keys
          FROM audit.change_log c
         CROSS JOIN LATERAL jsonb_each(c.new_values) e
         WHERE c.txid = v_tx AND c.operation = 'update' AND c.record_id IS NOT NULL AND e.value = 'null'::jsonb
           AND NOT EXISTS (SELECT 1 FROM audit.change_log d
                            WHERE d.txid = v_tx AND d.operation = 'delete' AND d.table_name = c.table_name AND d.record_id = c.record_id)
         GROUP BY c.table_name, c.record_id
    LOOP
        WITH u AS (
            UPDATE audit.change_log c
               SET old_values = (SELECT jsonb_object_agg(o.key, CASE WHEN o.key = ANY(r.keys) AND o.value <> 'null'::jsonb
                                                                     THEN to_jsonb('(destroyed)'::text) ELSE o.value END)
                                   FROM jsonb_each(c.old_values) o),
                   new_values = (SELECT jsonb_object_agg(o.key, CASE WHEN o.key = ANY(r.keys) AND o.value <> 'null'::jsonb
                                                                     THEN to_jsonb('(destroyed)'::text) ELSE o.value END)
                                   FROM jsonb_each(c.new_values) o)
             WHERE c.table_name = r.table_name AND c.record_id = r.record_id
               AND (EXISTS (SELECT 1 FROM jsonb_each(coalesce(c.old_values, '{}')) o
                             WHERE o.key = ANY(r.keys) AND o.value <> 'null'::jsonb AND o.value <> to_jsonb('(destroyed)'::text))
                    OR EXISTS (SELECT 1 FROM jsonb_each(coalesce(c.new_values, '{}')) o
                                WHERE o.key = ANY(r.keys) AND o.value <> 'null'::jsonb AND o.value <> to_jsonb('(destroyed)'::text)))
            RETURNING c.id
        )
        SELECT least(v_first, min(id)), v_n + count(*) INTO v_first, v_n FROM u;
    END LOOP;

    -- A search or case lookup that found a destroyed record keeps only that it happened: what was
    -- typed (a name, a number) goes.
    WITH u AS (
        UPDATE audit.access_log a
           SET detail = '(what was searched for went with a destroyed record)'
         WHERE a.action IN ('case-lookup', 'search') AND a.record_ids && v_ids
           AND a.detail IS DISTINCT FROM '(what was searched for went with a destroyed record)'
        RETURNING a.id
    )
    SELECT min(id), count(*) INTO v_first_a, v_m FROM u;
    v_n := v_n + v_m;

    IF v_first IS NOT NULL THEN
        v_prev := coalesce((SELECT hash FROM audit.change_log WHERE id = v_first - 1), sha256(''::bytea));
        FOR e_c IN SELECT * FROM audit.change_log WHERE id >= v_first ORDER BY id LOOP
            v_hash := sha256(v_prev || convert_to(audit.change_content(
                e_c.id, e_c.at, e_c.txid, e_c.table_name, e_c.record_id, e_c.operation, e_c.user_id,
                e_c.db_login, e_c.request_id, e_c.old_values, e_c.new_values), 'UTF8'));
            UPDATE audit.change_log SET prev_hash = v_prev, hash = v_hash WHERE id = e_c.id;
            v_prev := v_hash;
        END LOOP;
        UPDATE audit.chain_head SET last_hash = v_prev WHERE chain = 'change';
    END IF;
    IF v_first_a IS NOT NULL THEN
        v_prev := coalesce((SELECT hash FROM audit.access_log WHERE id = v_first_a - 1), sha256(''::bytea));
        FOR e_a IN SELECT * FROM audit.access_log WHERE id >= v_first_a ORDER BY id LOOP
            v_hash := sha256(v_prev || convert_to(audit.access_content(
                e_a.id, e_a.at, e_a.user_id, e_a.request_id, e_a.session_id, e_a.action, e_a.record_type, e_a.record_ids,
                e_a.case_id, e_a.detail), 'UTF8'));
            UPDATE audit.access_log SET prev_hash = v_prev, hash = v_hash WHERE id = e_a.id;
            v_prev := v_hash;
        END LOOP;
        UPDATE audit.chain_head SET last_hash = v_prev WHERE chain = 'access';
    END IF;
    RETURN v_n;
END
$$;
REVOKE ALL ON FUNCTION audit.purge_destroyed() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.purge_destroyed() TO mcm_owner;

RESET ROLE;

-- RET-4: an inquiry that goes with a case (0046) holds it too, by a PEP on it or a legal hold, since
-- reducing the case destroys it.
CREATE OR REPLACE VIEW mcm.retention_record AS
WITH today AS (
    SELECT (now() AT TIME ZONE 'America/Chicago')::date AS d
),
team AS (
    SELECT a.person_id,
           bool_or(a.ended_on IS NULL OR a.ended_on >= (SELECT d FROM today)) AS current,
           max(a.ended_on) AS ended_on
      FROM mcm.person_affiliation a
      JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id AND t.is_team
     GROUP BY a.person_id
),
policy AS (
    SELECT record_kind, years, action FROM mcm.retention_policy WHERE closing_category_id IS NULL
),
team_record AS (
    SELECT 'screening' AS kind, s.id, s.person_id, coalesce(s.completed_on, s.requested_on, (s.created_at AT TIME ZONE 'America/Chicago')::date) AS on_date
      FROM mcm.person_screening s
    UNION ALL
    SELECT 'reference', r.id, r.person_id, coalesce(r.checked_on, r.received_on, (r.created_at AT TIME ZONE 'America/Chicago')::date)
      FROM mcm.person_reference r
    UNION ALL
    SELECT 'incident', i.id, i.person_id, coalesce(i.resolved_on, i.occurred_on, (i.created_at AT TIME ZONE 'America/Chicago')::date)
      FROM mcm.person_incident i
    UNION ALL
    SELECT 'training', t.id, t.person_id, coalesce(t.completed_on, (t.created_at AT TIME ZONE 'America/Chicago')::date)
      FROM mcm.person_training t
),
records AS (
    SELECT 'case'::text AS record_kind, c.id AS record_id, NULL::uuid AS person_id,
           (c.closed_at AT TIME ZONE 'America/Chicago')::date AS clock_on,
           coalesce(pc.years, pd.years) AS years, 'statistics'::text AS action,
           CASE WHEN EXISTS (SELECT 1 FROM mcm.pep p
                              WHERE p.closed_at IS NULL
                                AND (EXISTS (SELECT 1 FROM mcm.case_participant cp WHERE cp.case_id = c.id AND cp.person_id = p.person_id)
                                     OR EXISTS (SELECT 1 FROM mcm.pep_link l WHERE l.case_id = c.id AND l.person_id = p.person_id)
                                     -- People on tips attached to the case (TIP-2) are linked to it too.
                                     OR EXISTS (SELECT 1 FROM mcm.tip_case tc JOIN mcm.inquiry i ON i.id = tc.inquiry_id
                                                 WHERE tc.case_id = c.id
                                                   AND (i.caller_person_id = p.person_id
                                                        OR EXISTS (SELECT 1 FROM mcm.inquiry_help_request h WHERE h.inquiry_id = i.id AND h.subject_person_id = p.person_id)
                                                        OR EXISTS (SELECT 1 FROM mcm.pep_link l WHERE l.inquiry_id = i.id AND l.person_id = p.person_id)))))
                     THEN 'Someone on the case is a PEP.'
                WHEN EXISTS (SELECT 1 FROM mcm.related_case rc JOIN mcm.case_file o ON o.id = CASE WHEN rc.case_a = c.id THEN rc.case_b ELSE rc.case_a END
                              WHERE (rc.case_a = c.id OR rc.case_b = c.id) AND rc.unlinked_at IS NULL AND o.status = 'open')
                     THEN 'A related case is open.'
                -- The inquiries that go with the case (0046): a PEP on one, or a legal hold on one,
                -- holds the case, since reducing it destroys them.
                WHEN EXISTS (SELECT 1 FROM mcm.case_inquiries(c.id) gi(id)
                              JOIN mcm.inquiry i ON i.id = gi.id
                              JOIN mcm.pep x ON x.closed_at IS NULL
                                            AND (x.person_id = i.caller_person_id
                                                 OR EXISTS (SELECT 1 FROM mcm.pep_link l WHERE l.inquiry_id = i.id AND l.person_id = x.person_id)
                                                 OR EXISTS (SELECT 1 FROM mcm.inquiry_help_request h WHERE h.inquiry_id = i.id AND h.subject_person_id = x.person_id)))
                     THEN 'Someone on an inquiry that goes with the case is a PEP.'
                WHEN EXISTS (SELECT 1 FROM mcm.case_inquiries(c.id) gi(id)
                              JOIN mcm.legal_hold h ON h.record_id = gi.id AND h.released_at IS NULL)
                     THEN 'An inquiry that goes with the case is on legal hold.' END AS automatic_hold
      FROM mcm.case_file c
      LEFT JOIN mcm.retention_policy pc ON pc.record_kind = 'case' AND pc.closing_category_id = c.closing_category_id AND pc.years IS NOT NULL
      LEFT JOIN policy pd ON pd.record_kind = 'case'
     WHERE c.status = 'closed'
    UNION ALL
    SELECT p.record_kind, i.id, NULL, (i.closed_at AT TIME ZONE 'America/Chicago')::date, p.years, p.action,
           CASE WHEN EXISTS (SELECT 1 FROM mcm.pep x
                              WHERE x.closed_at IS NULL
                                AND (x.person_id = i.caller_person_id
                                     OR EXISTS (SELECT 1 FROM mcm.pep_link l WHERE l.inquiry_id = i.id AND l.person_id = x.person_id)
                                     OR EXISTS (SELECT 1 FROM mcm.inquiry_help_request h WHERE h.inquiry_id = i.id AND h.subject_person_id = x.person_id)))
                THEN 'Someone on the inquiry is a PEP.' END
      FROM mcm.inquiry i
      JOIN mcm.inquiry_type t ON t.id = i.type_id
      JOIN policy p ON p.record_kind = CASE WHEN t.code = 'tip' THEN 'tip' ELSE 'inquiry' END
     WHERE i.status = 'closed'
       AND NOT EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = i.id AND x.case_id IS NOT NULL)
       AND NOT EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = i.id)
    UNION ALL
    SELECT r.kind, r.id, r.person_id, greatest(r.on_date, tm.ended_on), p.years, p.action, NULL
      FROM team_record r
      JOIN policy p ON p.record_kind = r.kind
      LEFT JOIN team tm ON tm.person_id = r.person_id
     WHERE NOT coalesce(tm.current, false)
)
SELECT r.record_kind, r.record_id, r.person_id, r.clock_on, r.years, r.action,
       (r.clock_on + make_interval(years => r.years))::date AS due_on,
       (r.clock_on + make_interval(years => r.years))::date <= (SELECT d FROM today) AS is_due,
       r.automatic_hold,
       h.id AS legal_hold_id, h.reason AS legal_hold_reason
  FROM records r
  LEFT JOIN mcm.legal_hold h ON h.record_id = r.record_id AND h.released_at IS NULL
 WHERE r.years IS NOT NULL AND r.clock_on IS NOT NULL;

-- RET-2, RET-7, RET-8: a Director reduces closed cases past their period to statistics. Each case
-- is checked again here, whatever the caller says: closed, due, not held, and one the Director
-- can see. One destruction is recorded for the lot, and the change log purged once.
CREATE FUNCTION mcm.reduce_cases(p_cases uuid[])
RETURNS integer
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    v_user  uuid := nullif(current_setting('app.user_id', true), '')::uuid;
    v_cases uuid[] := ARRAY(SELECT DISTINCT x FROM unnest(p_cases) x WHERE x IS NOT NULL);
    v_case  uuid;
BEGIN
    IF v_user IS NULL OR NOT mcm.user_has_role(v_user, 'director') THEN
        RAISE EXCEPTION 'Only a Director approves destruction (RET-2).' USING ERRCODE = 'MM001';
    END IF;
    IF cardinality(v_cases) = 0 THEN
        RAISE EXCEPTION 'Choose the cases to reduce to statistics.' USING ERRCODE = 'MM001';
    END IF;
    IF EXISTS (SELECT 1 FROM audit.change_log WHERE txid = txid_current()) THEN
        RAISE EXCEPTION 'A destruction runs in a transaction of its own.' USING ERRCODE = 'MM001';
    END IF;
    INSERT INTO mcm.destruction (record_kind, action, records, approved_by)
    VALUES ('case', 'statistics', cardinality(v_cases), v_user);
    FOREACH v_case IN ARRAY v_cases LOOP
        PERFORM 1 FROM mcm.case_file WHERE id = v_case FOR UPDATE;
        IF NOT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = v_case) OR NOT mcm.can_see_case(v_user, v_case) THEN
            RAISE EXCEPTION 'A case doesn''t exist, or you can''t see it.' USING ERRCODE = 'MM001';
        END IF;
        IF NOT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = v_case AND status = 'closed') THEN
            RAISE EXCEPTION 'An open case is never destroyed (RET-7).' USING ERRCODE = 'MM001';
        END IF;
        IF NOT EXISTS (SELECT 1 FROM mcm.retention_record r
                        WHERE r.record_kind = 'case' AND r.record_id = v_case AND r.is_due
                          AND r.automatic_hold IS NULL AND r.legal_hold_id IS NULL) THEN
            RAISE EXCEPTION 'Case % isn''t past its retention period, or it is held (RET-2, RET-4).', (SELECT number FROM mcm.case_file WHERE id = v_case) USING ERRCODE = 'MM001';
        END IF;
        PERFORM mcm.case_statistic_build(v_case);
        PERFORM mcm.destroy_case_records(v_case);
    END LOOP;
    -- Alerts and PEP file highlights (PEP-6) that pointed at a destroyed row go with it.
    DELETE FROM mcm.alert
     WHERE record_id IN (SELECT record_id FROM audit.change_log WHERE txid = txid_current() AND operation = 'delete');
    DELETE FROM mcm.pep_highlight
     WHERE item_id IN (SELECT record_id FROM audit.change_log WHERE txid = txid_current() AND operation = 'delete');
    PERFORM audit.purge_destroyed();
    RETURN cardinality(v_cases);
END
$$;
REVOKE ALL ON FUNCTION mcm.reduce_cases(uuid[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION mcm.reduce_cases(uuid[]) TO mcm_app;
