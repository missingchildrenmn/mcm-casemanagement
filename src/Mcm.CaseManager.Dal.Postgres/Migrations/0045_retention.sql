-- Retention (RET-1, RET-2, RET-4, RET-7): the periods the Administrator sets as MCM's policy says,
-- legal holds a Director places, and the records past their period for the retention review.
-- Nothing here destroys anything; until a period is set for a kind of record it is kept
-- indefinitely.

-- One row per kind of record; closed cases also have a row per closing category, which takes the
-- place of the row for all closed cases (closing_category_id null). years null: kept indefinitely.
-- Closed cases are always reduced to statistics (RET-8); the other kinds are destroyed or reduced.
CREATE TABLE mcm.retention_policy (
    id                   uuid PRIMARY KEY DEFAULT uuidv7(),
    record_kind          text NOT NULL CHECK (record_kind IN ('case', 'inquiry', 'tip', 'screening', 'reference', 'incident', 'training')),
    closing_category_id  uuid REFERENCES mcm.case_category (id),
    years                integer CHECK (years BETWEEN 1 AND 100),
    action               text NOT NULL CHECK (action IN ('destroy', 'statistics')),
    created_at           timestamptz NOT NULL,
    created_by           uuid,
    updated_at           timestamptz NOT NULL,
    updated_by           uuid,
    UNIQUE NULLS NOT DISTINCT (record_kind, closing_category_id),
    CHECK (closing_category_id IS NULL OR record_kind = 'case'),
    CHECK (record_kind <> 'case' OR action = 'statistics')
);
SELECT mcm.enable_standard_triggers('mcm.retention_policy');

-- A legal hold stops destruction of a record and its documents (RET-4) until a Director releases
-- it. A tip is held as an inquiry.
CREATE TABLE mcm.legal_hold (
    id              uuid PRIMARY KEY DEFAULT uuidv7(),
    record_kind     text NOT NULL CHECK (record_kind IN ('case', 'inquiry', 'screening', 'reference', 'incident', 'training')),
    record_id       uuid NOT NULL,
    reason          text NOT NULL CHECK (btrim(reason) <> '' AND char_length(reason) <= 2000),
    placed_by       uuid NOT NULL REFERENCES mcm.app_user (id),
    placed_at       timestamptz NOT NULL DEFAULT now(),
    released_by     uuid REFERENCES mcm.app_user (id),
    released_at     timestamptz,
    release_reason  text CHECK (char_length(release_reason) <= 2000),
    created_at      timestamptz NOT NULL,
    created_by      uuid,
    updated_at      timestamptz NOT NULL,
    updated_by      uuid,
    CHECK ((released_at IS NULL) = (released_by IS NULL))
);
CREATE UNIQUE INDEX legal_hold_active_idx ON mcm.legal_hold (record_id) WHERE released_at IS NULL;

-- A hold is never deleted, and the only change to it is its release, once.
CREATE FUNCTION mcm.legal_hold_keep()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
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
CREATE TRIGGER legal_hold_keep BEFORE UPDATE OR DELETE ON mcm.legal_hold
    FOR EACH ROW EXECUTE FUNCTION mcm.legal_hold_keep();

-- A record on legal hold can't be deleted, by any path (RET-4).
CREATE FUNCTION mcm.refuse_held_delete()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM mcm.legal_hold h WHERE h.record_id = OLD.id AND h.released_at IS NULL) THEN
        RAISE EXCEPTION 'This record is on legal hold, so it can''t be deleted.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN OLD;
END
$$;
CREATE TRIGGER case_file_held BEFORE DELETE ON mcm.case_file FOR EACH ROW EXECUTE FUNCTION mcm.refuse_held_delete();
CREATE TRIGGER inquiry_held BEFORE DELETE ON mcm.inquiry FOR EACH ROW EXECUTE FUNCTION mcm.refuse_held_delete();
CREATE TRIGGER person_screening_held BEFORE DELETE ON mcm.person_screening FOR EACH ROW EXECUTE FUNCTION mcm.refuse_held_delete();
CREATE TRIGGER person_reference_held BEFORE DELETE ON mcm.person_reference FOR EACH ROW EXECUTE FUNCTION mcm.refuse_held_delete();
CREATE TRIGGER person_incident_held BEFORE DELETE ON mcm.person_incident FOR EACH ROW EXECUTE FUNCTION mcm.refuse_held_delete();
CREATE TRIGGER person_training_held BEFORE DELETE ON mcm.person_training FOR EACH ROW EXECUTE FUNCTION mcm.refuse_held_delete();
SELECT mcm.enable_standard_triggers('mcm.legal_hold');

-- Every record with a retention period set, with the day its clock started, the day it is due
-- and what holds it. A closed case's clock starts when it last closed (RET-7: reopening stops it,
-- closing again starts it over); an open case is never listed. An inquiry or tip counts from when
-- it closed, and only while it never became a case and isn't attached to one (those go with the
-- case). A team member's screening, reference, incident or training record counts from the later
-- of its own date and the end of the person's last team position; while they hold a team position
-- it isn't due.
CREATE VIEW mcm.retention_record AS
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
                     THEN 'A related case is open.' END AS automatic_hold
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
