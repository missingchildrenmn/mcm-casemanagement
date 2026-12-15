-- Retention, stage 3 (RET-1, RET-2, RET-3, RET-5, RET-8, RET-9): a Director applies the retention
-- policy to every kind of record on the review, not only cases. One entry point,
-- mcm.apply_retention, replaces mcm.reduce_cases:
--   * a closed case is reduced to statistics, as before (0047);
--   * an inquiry or tip that never became a case is destroyed, or first reduced to the counts the
--     reports take from it, as its policy says;
--   * a team member's screening, reference letter, incident or training record is destroyed.
-- Every record is checked again here, the destruction recorded before anything changes, and the
-- change log purged of what went (audit.purge_destroyed, 0047).

-- Team records have nothing the reports count, so their only action is to destroy them.
UPDATE mcm.retention_policy SET action = 'destroy'
 WHERE record_kind IN ('screening', 'reference', 'incident', 'training') AND action <> 'destroy';
ALTER TABLE mcm.retention_policy
    ADD CONSTRAINT retention_policy_team_destroy CHECK (record_kind IN ('case', 'inquiry', 'tip') OR action = 'destroy');

-- RET-9: an inquiry reduced to statistics keeps its counts with no case record behind them.
ALTER TABLE mcm.case_statistic_count ALTER COLUMN statistic_id DROP NOT NULL;

-- The people an inquiry names, who go with it unless a kept record links them (RET-8).
CREATE FUNCTION mcm.inquiry_people(p_inq uuid[])
RETURNS SETOF uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT DISTINCT y.x FROM (
        SELECT caller_person_id AS x FROM mcm.inquiry WHERE id = ANY(p_inq)
        UNION SELECT subject_person_id FROM mcm.inquiry_help_request WHERE inquiry_id = ANY(p_inq)
        UNION SELECT contact_person_id FROM mcm.referral WHERE inquiry_id = ANY(p_inq)
        UNION SELECT agency_person_id FROM mcm.activity WHERE inquiry_id = ANY(p_inq)
        UNION SELECT interpreter_person_id FROM mcm.activity WHERE inquiry_id = ANY(p_inq)) y
     WHERE y.x IS NOT NULL
$$;

-- As 0047's, and also as if the inquiries p_inq were already gone (for the review of an inquiry).
DROP FUNCTION mcm.person_is_kept(uuid, uuid);
CREATE FUNCTION mcm.person_is_kept(p_person uuid, p_case uuid DEFAULT NULL, p_inq uuid[] DEFAULT '{}')
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH gone AS (SELECT x AS id FROM mcm.case_inquiries(p_case) x WHERE p_case IS NOT NULL
                  UNION SELECT unnest(p_inq))
    SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.inquiry WHERE caller_person_id = p_person AND id NOT IN (SELECT id FROM gone))
        OR EXISTS (SELECT 1 FROM mcm.inquiry_help_request WHERE subject_person_id = p_person AND inquiry_id NOT IN (SELECT id FROM gone))
        OR EXISTS (SELECT 1 FROM mcm.activity WHERE (agency_person_id = p_person OR interpreter_person_id = p_person)
                      AND (p_case IS NULL OR case_id IS DISTINCT FROM p_case) AND (inquiry_id IS NULL OR inquiry_id NOT IN (SELECT id FROM gone)))
        -- A task names one record only (a person, an inquiry or a case), so a task about the person keeps them.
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
        OR EXISTS (SELECT 1 FROM mcm.pep_link WHERE person_id = p_person
                      AND (p_case IS NULL OR case_id IS DISTINCT FROM p_case)
                      AND (inquiry_id IS NULL OR inquiry_id NOT IN (SELECT id FROM gone))
                      AND (via_inquiry_id IS NULL OR via_inquiry_id NOT IN (SELECT id FROM gone)))
        OR EXISTS (SELECT 1 FROM mcm.pep_record WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_record_person WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_note WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_summary WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.pep_highlight WHERE person_id = p_person)
        OR EXISTS (SELECT 1 FROM mcm.time_entry WHERE person_id = p_person)
$$;

REVOKE ALL ON FUNCTION mcm.person_is_kept(uuid, uuid, uuid[]) FROM PUBLIC, mcm_app;

-- The review reads files kept through mcm.retention_files_kept now.
REVOKE ALL ON FUNCTION mcm.case_files_kept(uuid) FROM mcm_app;

-- RET-5, for the review: how many of a record's files stay when the policy is applied to it,
-- because a record that is kept links them too.
CREATE FUNCTION mcm.retention_files_kept(p_kind text, p_id uuid)
RETURNS integer
LANGUAGE sql STABLE
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
    WITH people AS (SELECT x FROM mcm.inquiry_people(ARRAY[p_id]) x WHERE p_kind IN ('inquiry', 'tip')),
    gone_people AS (SELECT y.x AS id FROM (SELECT x FROM people
                                           UNION SELECT p.id FROM mcm.person p WHERE p.merged_into IN (SELECT x FROM people)) y
                     WHERE NOT mcm.person_is_kept(y.x, NULL, ARRAY[p_id])),
    gone_links AS (
        SELECT l.id, l.document_id FROM mcm.document_link l
         WHERE (p_kind IN ('inquiry', 'tip') AND (l.inquiry_id = p_id OR l.person_id IN (SELECT id FROM gone_people)))
            OR (p_kind NOT IN ('case', 'inquiry', 'tip') AND l.team_kind = p_kind AND l.team_record_id = p_id))
    -- For a Director's review only.
    SELECT CASE WHEN NOT mcm.user_has_role(nullif(current_setting('app.user_id', true), '')::uuid, 'director') THEN 0
                WHEN p_kind = 'case' THEN mcm.case_files_kept(p_id)
                ELSE (SELECT count(DISTINCT g.document_id)::int FROM gone_links g
                       WHERE EXISTS (SELECT 1 FROM mcm.document_link o WHERE o.document_id = g.document_id AND o.id NOT IN (SELECT id FROM gone_links)))
           END
$$;
REVOKE ALL ON FUNCTION mcm.retention_files_kept(text, uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION mcm.retention_files_kept(text, uuid) TO mcm_app;
-- The counts an inquiry that never became a case adds to the reports (RET-9), as 0046 keeps them
-- for a case: by month, list value or code, and whether it came from the paper files.
CREATE FUNCTION mcm.inquiry_statistic_build(p_inq uuid)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF current_setting('mcm.reduced_' || replace(p_inq::text, '-', ''), true) = 'yes' THEN
        RAISE EXCEPTION 'This inquiry has already been reduced to statistics.' USING ERRCODE = 'MM001';
    END IF;
    PERFORM set_config('mcm.reduced_' || replace(p_inq::text, '-', ''), 'yes', true);

    INSERT INTO mcm.case_statistic_count (statistic_id, kind, key, month, from_paper, n)
    SELECT NULL, x.kind, x.key, x.month, x.from_paper, sum(x.n)
      FROM (
        SELECT 'inquiry_type' AS kind, i.type_id::text AS key, date_trunc('month', i.received_at AT TIME ZONE 'America/Chicago')::date AS month,
               i.back_entered AS from_paper, 1::numeric AS n
          FROM mcm.inquiry i WHERE i.id = p_inq
        UNION ALL
        SELECT 'inquiry_channel', coalesce(i.channel, 'not_recorded'), date_trunc('month', i.received_at AT TIME ZONE 'America/Chicago')::date,
               i.back_entered, 1
          FROM mcm.inquiry i WHERE i.id = p_inq
        UNION ALL
        SELECT 'intake_decision', x.decision, date_trunc('month', x.assessed_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(NULL, x.inquiry_id, (x.assessed_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.intake x WHERE x.inquiry_id = p_inq
        UNION ALL
        SELECT 'activity_type', a.type_id::text, date_trunc('month', a.occurred_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(NULL, a.inquiry_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.activity a WHERE a.inquiry_id = p_inq
        UNION ALL
        SELECT 'interpreter_language', a.interpreter_language_id::text, date_trunc('month', a.occurred_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(NULL, a.inquiry_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.activity a WHERE a.interpreter_language_id IS NOT NULL AND a.inquiry_id = p_inq
        UNION ALL
        SELECT 'referral_agency', r.organization_id::text, date_trunc('month', r.referred_on)::date,
               mcm.from_paper(NULL, r.inquiry_id, r.referred_on), 1
          FROM mcm.referral r WHERE r.organization_id IS NOT NULL AND r.inquiry_id = p_inq
        UNION ALL
        SELECT 'referral_status', r.status, date_trunc('month', r.referred_on)::date,
               mcm.from_paper(NULL, r.inquiry_id, r.referred_on), 1
          FROM mcm.referral r WHERE r.inquiry_id = p_inq
        UNION ALL
        SELECT CASE WHEN (t.completed_at AT TIME ZONE 'America/Chicago')::date <= t.due_on THEN 'task_on_time' ELSE 'task_late' END,
               'task', date_trunc('month', t.completed_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(NULL, t.inquiry_id, (t.completed_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.task t
         WHERE t.status = 'done' AND t.due_on IS NOT NULL AND t.completed_at IS NOT NULL AND t.inquiry_id = p_inq
      ) x
     GROUP BY x.kind, x.key, x.month, x.from_paper;
END
$$;

-- Destroys inquiries that never became a case, and everything only theirs: intakes, activities,
-- referrals, tasks, help requests, tip details, history, the files linked only to them (RET-5) and
-- the people no kept record links to (RET-8). Kept: volunteers' hours (without the activity or its
-- note), and inquiries that named one of them as related (without that link).
CREATE FUNCTION mcm.destroy_inquiry_records(p_inq uuid[])
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_people uuid[] := ARRAY(SELECT mcm.inquiry_people(p_inq));
    v_docs   uuid[] := ARRAY(SELECT DISTINCT document_id FROM mcm.document_link WHERE inquiry_id = ANY(p_inq));
BEGIN
    DELETE FROM mcm.document_link WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.task WHERE inquiry_id = ANY(p_inq);
    UPDATE mcm.time_entry SET activity_id = NULL, note = NULL
     WHERE activity_id IN (SELECT id FROM mcm.activity WHERE inquiry_id = ANY(p_inq));
    DELETE FROM mcm.activity WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.referral_status_history WHERE referral_id IN (SELECT id FROM mcm.referral WHERE inquiry_id = ANY(p_inq));
    DELETE FROM mcm.referral WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.pep_link WHERE inquiry_id = ANY(p_inq);
    -- A link to a kept case made through the tip (PEP-5) stays, without the tip.
    UPDATE mcm.pep_link SET via_inquiry_id = NULL WHERE via_inquiry_id = ANY(p_inq);
    DELETE FROM mcm.tip_case WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.intake WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.alert WHERE record_id = ANY(p_inq);
    UPDATE mcm.inquiry SET related_inquiry_id = NULL WHERE related_inquiry_id = ANY(p_inq) AND NOT (id = ANY(p_inq));
    UPDATE mcm.inquiry SET related_inquiry_id = NULL WHERE id = ANY(p_inq) AND related_inquiry_id IS NOT NULL;
    DELETE FROM mcm.inquiry_status_history WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.inquiry_help_request WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.inquiry_tip WHERE inquiry_id = ANY(p_inq);
    DELETE FROM mcm.inquiry WHERE id = ANY(p_inq);
    DELETE FROM mcm.legal_hold WHERE record_id = ANY(p_inq);

    PERFORM mcm.destroy_unlinked_documents(v_docs);
    PERFORM mcm.destroy_unlinked_people(v_people);
END
$$;

-- Destroys one team record (screening, reference letter, incident or training) and the files
-- linked only to it (RET-5). The team member stays.
CREATE FUNCTION mcm.destroy_team_record(p_kind text, p_id uuid)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_docs uuid[] := ARRAY(SELECT DISTINCT document_id FROM mcm.document_link WHERE team_kind = p_kind AND team_record_id = p_id);
BEGIN
    DELETE FROM mcm.document_link WHERE team_kind = p_kind AND team_record_id = p_id;
    DELETE FROM mcm.alert WHERE record_id = p_id;
    CASE p_kind
        WHEN 'screening' THEN DELETE FROM mcm.person_screening WHERE id = p_id;
        WHEN 'reference' THEN DELETE FROM mcm.person_reference WHERE id = p_id;
        WHEN 'incident' THEN DELETE FROM mcm.person_incident WHERE id = p_id;
        WHEN 'training' THEN DELETE FROM mcm.person_training WHERE id = p_id;
    END CASE;
    DELETE FROM mcm.legal_hold WHERE record_id = p_id;
    PERFORM mcm.destroy_unlinked_documents(v_docs);
END
$$;

REVOKE ALL ON FUNCTION mcm.inquiry_people(uuid[]) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.inquiry_statistic_build(uuid) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.destroy_inquiry_records(uuid[]) FROM PUBLIC, mcm_app;
REVOKE ALL ON FUNCTION mcm.destroy_team_record(text, uuid) FROM PUBLIC, mcm_app;

-- RET-2, RET-3: a Director applies the policy to the records chosen on the review. Each record is
-- checked again, whatever the caller says: past its period, not held, and one the Director can see
-- (a Director's own team records are another Director's to review). All or none. One destruction
-- is recorded per kind and action, before anything else changes, and the change log is purged once.
-- p_actions holds, for each id, the action the Director confirmed (destroy or statistics): if the
-- policy has changed since, the lot is refused rather than doing something else.
CREATE FUNCTION mcm.apply_retention(p_ids uuid[], p_actions text[])
RETURNS integer
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    v_user   uuid := nullif(current_setting('app.user_id', true), '')::uuid;
    v_me     uuid;
    v_ids    uuid[] := ARRAY(SELECT DISTINCT x FROM unnest(p_ids) x WHERE x IS NOT NULL);
    v_seen   integer;
    v_n      integer;
    v_chosen mcm.retention_record[];
    v_r      mcm.retention_record;
BEGIN
    IF v_user IS NULL OR NOT mcm.user_has_role(v_user, 'director') THEN
        RAISE EXCEPTION 'Only a Director approves destruction (RET-2).' USING ERRCODE = 'MM001';
    END IF;
    IF cardinality(v_ids) = 0 THEN
        RAISE EXCEPTION 'Choose the records to apply the policy to.' USING ERRCODE = 'MM001';
    END IF;
    IF cardinality(p_ids) IS DISTINCT FROM cardinality(p_actions) OR cardinality(v_ids) <> cardinality(p_ids) THEN
        RAISE EXCEPTION 'Each record chosen needs the action that was confirmed for it.' USING ERRCODE = 'MM001';
    END IF;
    IF EXISTS (SELECT 1 FROM audit.change_log WHERE txid = txid_current()) THEN
        RAISE EXCEPTION 'A destruction runs in a transaction of its own.' USING ERRCODE = 'MM001';
    END IF;
    SELECT person_id INTO v_me FROM mcm.app_user WHERE id = v_user;

    -- Lock what is chosen, then check it all before changing anything.
    PERFORM 1 FROM mcm.case_file WHERE id = ANY(v_ids) FOR UPDATE;
    PERFORM 1 FROM mcm.inquiry WHERE id = ANY(v_ids) FOR UPDATE;
    PERFORM 1 FROM mcm.person_screening WHERE id = ANY(v_ids) FOR UPDATE;
    PERFORM 1 FROM mcm.person_reference WHERE id = ANY(v_ids) FOR UPDATE;
    PERFORM 1 FROM mcm.person_incident WHERE id = ANY(v_ids) FOR UPDATE;
    PERFORM 1 FROM mcm.person_training WHERE id = ANY(v_ids) FOR UPDATE;
    -- A team record's clock runs from leaving the team: lock its person, which also holds off a new
    -- team position (whose key check needs the row) until this is done.
    PERFORM 1 FROM mcm.person
     WHERE id IN (SELECT person_id FROM mcm.person_screening WHERE id = ANY(v_ids)
                         UNION SELECT person_id FROM mcm.person_reference WHERE id = ANY(v_ids)
                         UNION SELECT person_id FROM mcm.person_incident WHERE id = ANY(v_ids)
                         UNION SELECT person_id FROM mcm.person_training WHERE id = ANY(v_ids))
       FOR UPDATE;
    v_chosen := ARRAY(
    SELECT r::mcm.retention_record
      FROM mcm.retention_record r
     WHERE r.record_id = ANY(v_ids) AND r.is_due AND r.automatic_hold IS NULL AND r.legal_hold_id IS NULL
       AND CASE r.record_kind
               WHEN 'case' THEN mcm.can_see_case(v_user, r.record_id)
               WHEN 'inquiry' THEN mcm.can_see_inquiry(v_user, r.record_id)
               WHEN 'tip' THEN mcm.can_see_inquiry(v_user, r.record_id)
               ELSE mcm.can_see_team_record(v_user, r.record_kind, r.record_id)
                    AND mcm.team_record_person(r.record_kind, r.record_id) IS DISTINCT FROM v_me
           END
     ORDER BY r.record_kind, r.record_id);
    v_n := cardinality(v_chosen);
    SELECT count(*) INTO v_seen FROM unnest(v_chosen) c JOIN unnest(p_ids, p_actions) a (id, action) ON a.id = c.record_id
     WHERE a.action IS DISTINCT FROM c.action;
    IF v_seen > 0 THEN
        RAISE EXCEPTION 'The retention policy changed since the review was opened; open it again and confirm what happens now.' USING ERRCODE = 'MM001';
    END IF;
    IF v_n <> cardinality(v_ids) THEN
        RAISE EXCEPTION '% of the % records chosen %, held, open, or not yours to review (RET-2, RET-4, RET-7); nothing was changed.',
            cardinality(v_ids) - v_n, cardinality(v_ids),
            CASE WHEN cardinality(v_ids) - v_n = 1 THEN 'isn''t past its period' ELSE 'aren''t past their period' END
            USING ERRCODE = 'MM001';
    END IF;

    -- RET-3: what kind of record, how many, when and by whom; recorded first.
    INSERT INTO mcm.destruction (record_kind, action, records, approved_by)
    SELECT c.record_kind, c.action, count(*), v_user FROM unnest(v_chosen) c GROUP BY c.record_kind, c.action;

    FOREACH v_r IN ARRAY v_chosen LOOP
        IF v_r.record_kind = 'case' THEN
            PERFORM mcm.case_statistic_build(v_r.record_id);
            PERFORM mcm.destroy_case_records(v_r.record_id);
        ELSIF v_r.record_kind IN ('inquiry', 'tip') THEN
            IF v_r.action = 'statistics' THEN
                PERFORM mcm.inquiry_statistic_build(v_r.record_id);
            END IF;
            PERFORM mcm.destroy_inquiry_records(ARRAY[v_r.record_id]);
        ELSE
            PERFORM mcm.destroy_team_record(v_r.record_kind, v_r.record_id);
        END IF;
    END LOOP;

    -- Alerts and PEP file highlights (PEP-6) that pointed at a destroyed row go with it.
    DELETE FROM mcm.alert
     WHERE record_id IN (SELECT record_id FROM audit.change_log WHERE txid = txid_current() AND operation = 'delete');
    DELETE FROM mcm.pep_highlight
     WHERE item_id IN (SELECT record_id FROM audit.change_log WHERE txid = txid_current() AND operation = 'delete');
    PERFORM audit.purge_destroyed();
    RETURN v_n;
END
$$;
REVOKE ALL ON FUNCTION mcm.apply_retention(uuid[], text[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION mcm.apply_retention(uuid[], text[]) TO mcm_app;

-- One entry point: the case-only procedure goes.
DROP FUNCTION mcm.reduce_cases(uuid[]);
