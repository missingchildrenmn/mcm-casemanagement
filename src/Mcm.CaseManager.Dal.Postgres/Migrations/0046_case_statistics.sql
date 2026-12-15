-- RET-8, RET-9: what remains of a closed case once it is reduced to statistics, and the counts the
-- reports keep taking from it. Only list values (categories, tags, types, codes), months and
-- counts: no case number, no exact date of the case, place, name or free text. The rows' own
-- stamps and the change log record when they were written, which is when the case was destroyed:
-- that ties a record to the destroyed case's id, whose content is purged.
-- Reducing a case (the next migration) writes these rows in the transaction that destroys it;
-- the statistics and tag reports count them with live records, a month at a time.

-- Ids are random (not uuidv7, which carries the time it was written).
CREATE TABLE mcm.case_statistic (
    id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    opened_month         date NOT NULL CHECK (extract(day FROM opened_month) = 1),
    closed_month         date NOT NULL CHECK (extract(day FROM closed_month) = 1 AND closed_month >= opened_month),
    days_open            integer NOT NULL CHECK (days_open >= 0),
    opening_category_id  uuid NOT NULL REFERENCES mcm.case_category (id),
    closing_category_id  uuid REFERENCES mcm.case_category (id),
    -- The report's age group of the case's subjects (RPT-1): Adult, Minor, Adults and minors,
    -- Age not known, Not recorded.
    age_group            text NOT NULL CHECK (age_group IN ('Adult', 'Minor', 'Adults and minors', 'Age not known', 'Not recorded')),
    -- HIST-3: entered from the paper files; its opening is always paper, its closure when dated
    -- before the day it was entered.
    back_entered         boolean NOT NULL,
    closed_from_paper    boolean NOT NULL,
    -- For a back-entered case: the month it was entered in the app; without paper records, the tag
    -- report's "any time" mode counts it only from then.
    entered_month        date CHECK (extract(day FROM entered_month) = 1),
    -- RPT-6: the tags the case had when it closed, and every tag it had at any time.
    closure_tag_ids      uuid[] NOT NULL DEFAULT '{}',
    tag_ids              uuid[] NOT NULL DEFAULT '{}',
    created_at           timestamptz NOT NULL,
    created_by           uuid,
    updated_at           timestamptz NOT NULL,
    updated_by           uuid
);
SELECT mcm.enable_standard_triggers('mcm.case_statistic');
CREATE INDEX case_statistic_months_idx ON mcm.case_statistic (opened_month, closed_month);

-- Counts by month of what happened on the case and its inquiries, for the report tables that
-- aren't about the case itself. key is a list value's id, or a code (channel, decision, status).
CREATE TABLE mcm.case_statistic_count (
    id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    statistic_id  uuid NOT NULL REFERENCES mcm.case_statistic (id),
    kind          text NOT NULL CHECK (kind IN (
                      'inquiry_type', 'inquiry_channel', 'intake_decision', 'activity_type', 'interpreter_language',
                      'referral_agency', 'referral_status', 'task_on_time', 'task_late')),
    key           text NOT NULL,
    month         date NOT NULL CHECK (extract(day FROM month) = 1),
    from_paper    boolean NOT NULL,
    n             numeric NOT NULL CHECK (n > 0),
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid
);
SELECT mcm.enable_standard_triggers('mcm.case_statistic_count');
CREATE INDEX case_statistic_count_idx ON mcm.case_statistic_count (kind, month);
CREATE INDEX case_statistic_count_statistic_idx ON mcm.case_statistic_count (statistic_id);

-- The inquiries that go with a case when it is reduced: the one it was opened from (with every
-- intake of it) and tips attached to it, as long as no other case is linked to them (by an intake
-- that opened it, or as an attached tip). An inquiry linked to another case stays, without its
-- link to this one.
CREATE FUNCTION mcm.case_inquiries(p_case uuid)
RETURNS SETOF uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH linked AS (
        SELECT x.inquiry_id, x.case_id FROM mcm.intake x WHERE x.case_id IS NOT NULL
        UNION
        SELECT tc.inquiry_id, tc.case_id FROM mcm.tip_case tc
    )
    SELECT DISTINCT l.inquiry_id FROM linked l
     WHERE l.case_id = p_case
       AND NOT EXISTS (SELECT 1 FROM linked o WHERE o.inquiry_id = l.inquiry_id AND o.case_id <> p_case)
$$;

-- Writes the statistics record of a closed case (RET-8) and returns its id. It reads the case and
-- changes nothing else; the caller destroys the case in the same transaction.
CREATE FUNCTION mcm.case_statistic_build(p_case uuid)
RETURNS uuid
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_id      uuid;
    v_entered date;
BEGIN
    PERFORM 1 FROM mcm.case_file WHERE id = p_case FOR UPDATE;
    IF NOT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = p_case AND status = 'closed') THEN
        RAISE EXCEPTION 'Only a closed case is reduced to statistics (RET-7).' USING ERRCODE = 'check_violation';
    END IF;
    -- Once per case: the caller destroys the case in this same transaction, so a later transaction
    -- finds no case to build from; a second build in this one would count it twice for good.
    IF current_setting('mcm.reduced_' || replace(p_case::text, '-', ''), true) = 'yes' THEN
        RAISE EXCEPTION 'This case has already been reduced to statistics.' USING ERRCODE = 'check_violation';
    END IF;
    PERFORM set_config('mcm.reduced_' || replace(p_case::text, '-', ''), 'yes', true);
    SELECT (c.created_at AT TIME ZONE 'America/Chicago')::date INTO v_entered FROM mcm.case_file c WHERE c.id = p_case;

    INSERT INTO mcm.case_statistic (opened_month, closed_month, days_open, opening_category_id, closing_category_id, age_group,
                                    back_entered, closed_from_paper, entered_month, closure_tag_ids, tag_ids)
    SELECT date_trunc('month', c.opened_at AT TIME ZONE 'America/Chicago')::date,
           date_trunc('month', c.closed_at AT TIME ZONE 'America/Chicago')::date,
           greatest((c.closed_at AT TIME ZONE 'America/Chicago')::date - (c.opened_at AT TIME ZONE 'America/Chicago')::date, 0),
           c.opening_category_id, c.closing_category_id,
           (SELECT CASE WHEN count(cp.id) = 0 THEN 'Not recorded'
                        WHEN bool_or(a.grp IS NULL) THEN 'Age not known'
                        WHEN bool_and(a.grp = 'adult') THEN 'Adult'
                        WHEN bool_and(a.grp = 'minor') THEN 'Minor'
                        ELSE 'Adults and minors' END
              FROM mcm.case_participant cp
              LEFT JOIN LATERAL (SELECT mcm.subject_age_group(c.id, cp.person_id) AS grp) a ON true
             WHERE cp.case_id = c.id AND cp.role = 'subject'),
           c.back_entered,
           c.back_entered AND (c.closed_at AT TIME ZONE 'America/Chicago')::date < v_entered,
           CASE WHEN c.back_entered THEN date_trunc('month', v_entered)::date END,
           coalesce((SELECT array_agg(DISTINCT ct.tag_id) FROM mcm.case_tag ct
                      WHERE ct.case_id = c.id AND ct.added_at <= c.closed_at AND (ct.removed_at IS NULL OR ct.removed_at > c.closed_at)), '{}'),
           coalesce((SELECT array_agg(DISTINCT ct.tag_id) FROM mcm.case_tag ct WHERE ct.case_id = c.id), '{}')
      FROM mcm.case_file c WHERE c.id = p_case
    RETURNING id INTO v_id;

    INSERT INTO mcm.case_statistic_count (statistic_id, kind, key, month, from_paper, n)
    SELECT v_id, x.kind, x.key, x.month, x.from_paper, sum(x.n)
      FROM (
        SELECT 'inquiry_type' AS kind, i.type_id::text AS key, date_trunc('month', i.received_at AT TIME ZONE 'America/Chicago')::date AS month,
               i.back_entered AS from_paper, 1::numeric AS n
          FROM mcm.inquiry i WHERE i.id IN (SELECT mcm.case_inquiries(p_case))
        UNION ALL
        SELECT 'inquiry_channel', coalesce(i.channel, 'not_recorded'), date_trunc('month', i.received_at AT TIME ZONE 'America/Chicago')::date,
               i.back_entered, 1
          FROM mcm.inquiry i WHERE i.id IN (SELECT mcm.case_inquiries(p_case))
        UNION ALL
        -- An intake goes with the case it opened, and with its inquiry otherwise (as in the report).
        SELECT 'intake_decision', x.decision, date_trunc('month', x.assessed_at AT TIME ZONE 'America/Chicago')::date,
               CASE WHEN x.case_id IS NOT NULL THEN mcm.from_paper(x.case_id, NULL, (x.assessed_at AT TIME ZONE 'America/Chicago')::date)
                    ELSE mcm.from_paper(NULL, x.inquiry_id, (x.assessed_at AT TIME ZONE 'America/Chicago')::date) END, 1
          FROM mcm.intake x WHERE x.inquiry_id IN (SELECT mcm.case_inquiries(p_case)) OR x.case_id = p_case
        UNION ALL
        SELECT 'activity_type', a.type_id::text, date_trunc('month', a.occurred_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(a.case_id, a.inquiry_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.activity a WHERE a.case_id = p_case OR a.inquiry_id IN (SELECT mcm.case_inquiries(p_case))
        UNION ALL
        SELECT 'interpreter_language', a.interpreter_language_id::text, date_trunc('month', a.occurred_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(a.case_id, a.inquiry_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.activity a
         WHERE a.interpreter_language_id IS NOT NULL AND (a.case_id = p_case OR a.inquiry_id IN (SELECT mcm.case_inquiries(p_case)))
        UNION ALL
        SELECT 'referral_agency', r.organization_id::text, date_trunc('month', r.referred_on)::date,
               mcm.from_paper(r.case_id, r.inquiry_id, r.referred_on), 1
          FROM mcm.referral r WHERE r.organization_id IS NOT NULL AND (r.case_id = p_case OR r.inquiry_id IN (SELECT mcm.case_inquiries(p_case)))
        UNION ALL
        SELECT 'referral_status', r.status, date_trunc('month', r.referred_on)::date,
               mcm.from_paper(r.case_id, r.inquiry_id, r.referred_on), 1
          FROM mcm.referral r WHERE r.case_id = p_case OR r.inquiry_id IN (SELECT mcm.case_inquiries(p_case))
        UNION ALL
        -- RPT-2: done tasks with a due date, on time or late, by the month they were done.
        SELECT CASE WHEN (t.completed_at AT TIME ZONE 'America/Chicago')::date <= t.due_on THEN 'task_on_time' ELSE 'task_late' END,
               'task', date_trunc('month', t.completed_at AT TIME ZONE 'America/Chicago')::date,
               mcm.from_paper(t.case_id, t.inquiry_id, (t.completed_at AT TIME ZONE 'America/Chicago')::date), 1
          FROM mcm.task t
         WHERE t.status = 'done' AND t.due_on IS NOT NULL AND t.completed_at IS NOT NULL
           AND (t.case_id = p_case OR t.inquiry_id IN (SELECT mcm.case_inquiries(p_case)))

      ) x
     GROUP BY x.kind, x.key, x.month, x.from_paper;

    RETURN v_id;
END
$$;

-- Only the destruction procedure (SECURITY DEFINER, owned by mcm_owner) writes statistics
-- records; the application reads them for the reports.
REVOKE INSERT, UPDATE, DELETE ON mcm.case_statistic, mcm.case_statistic_count FROM mcm_app;
REVOKE ALL ON FUNCTION mcm.case_statistic_build(uuid) FROM PUBLIC, mcm_app;
