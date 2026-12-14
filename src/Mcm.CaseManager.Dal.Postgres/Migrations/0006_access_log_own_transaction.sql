-- The access log is written on its own connection and committed at once, outside the
-- business transaction, so an entry survives a rollback of the work it describes (for
-- example a failed save, or a read that errors after the data was shown).
--
-- 0001's audit.write_access locked the change-log chain head before the access head, a lock
-- order meant for both logs being written in one transaction. With the access entry on its
-- own connection, that lock would wait for the business transaction that holds the change head
-- (after it changed rows) while that transaction waits for the access entry: a hang the
-- database can't see. The two chains are independent, so the access write now locks only its
-- own head. The change log stays in the business transaction (triggers): it records exactly
-- the changes that were committed.
CREATE OR REPLACE FUNCTION audit.write_access(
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
