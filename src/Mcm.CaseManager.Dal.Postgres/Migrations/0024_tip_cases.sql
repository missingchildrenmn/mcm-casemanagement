-- Stage 9c (first part): tips attached to cases (TIP-5 to TIP-8, TIP-12, TIP-13) and the new-tip
-- alert (TIP-6, HOME-4). data-model.md "tip_case" and "Access to tips".

CREATE TABLE mcm.tip_case (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id   uuid NOT NULL REFERENCES mcm.inquiry (id),
    case_id      uuid NOT NULL REFERENCES mcm.case_file (id),
    attached_by  uuid REFERENCES mcm.app_user (id),
    attached_at  timestamptz NOT NULL DEFAULT now(),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    UNIQUE (inquiry_id, case_id)
);
CREATE INDEX tip_case_case_idx ON mcm.tip_case (case_id);
SELECT mcm.enable_standard_triggers('mcm.tip_case');
-- An attachment is added or removed, never changed: the change log keeps every attach and detach (TIP-8).
REVOKE UPDATE ON mcm.tip_case FROM mcm_app;

-- Only an inquiry of the tip type is attached to cases.
CREATE FUNCTION mcm.tip_case_check_tip()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM mcm.inquiry i JOIN mcm.inquiry_type t ON t.id = i.type_id
                    WHERE i.id = NEW.inquiry_id AND t.code = 'tip') THEN
        RAISE EXCEPTION 'Only a tip is attached to a case.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER tip_case_check_tip
    BEFORE INSERT ON mcm.tip_case
    FOR EACH ROW EXECUTE FUNCTION mcm.tip_case_check_tip();

-- And a tip attached to a case stays a tip: who sees it depends on its cases, and another type
-- would put it back in front of the whole intake team. Detach it first.
CREATE FUNCTION mcm.inquiry_keep_attached_tip()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.type_id IS DISTINCT FROM OLD.type_id
       AND EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = OLD.id) THEN
        RAISE EXCEPTION 'A tip attached to a case stays a tip.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER inquiry_keep_attached_tip
    BEFORE UPDATE OF type_id ON mcm.inquiry
    FOR EACH ROW EXECUTE FUNCTION mcm.inquiry_keep_attached_tip();

-- The tip is still within its intake window (TIP-12).
CREATE FUNCTION mcm.tip_in_window(p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (SELECT 1 FROM mcm.inquiry i
                    WHERE i.id = p_inquiry AND now() < i.recorded_at + make_interval(hours => mcm.tip_window_hours()))
$$;

-- TEAM-8: an inquiry about or from a team member is hidden from all but Directors and its
-- recorder; and now also seen by those assigned to a case it is attached to.
CREATE OR REPLACE FUNCTION mcm.inquiry_hidden_from(p_user uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH people AS (
        SELECT i.caller_person_id AS person_id FROM mcm.inquiry i WHERE i.id = p_inquiry
        UNION SELECT h.subject_person_id FROM mcm.inquiry_help_request h WHERE h.inquiry_id = p_inquiry
    ),
    me AS (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
    SELECT EXISTS (SELECT 1 FROM people p, me WHERE p.person_id IS NOT NULL AND p.person_id = me.person_id)
        OR (EXISTS (SELECT 1 FROM people p WHERE p.person_id IS NOT NULL AND mcm.is_team_person(p.person_id))
            AND NOT mcm.user_has_role(p_user, 'director')
            AND NOT EXISTS (SELECT 1 FROM mcm.inquiry i WHERE i.id = p_inquiry AND i.recorded_by = p_user)
            AND NOT EXISTS (SELECT 1 FROM mcm.tip_case tc JOIN mcm.case_assignment a ON a.case_id = tc.case_id
                             WHERE tc.inquiry_id = p_inquiry AND a.user_id = p_user AND a.ended_at IS NULL))
$$;

-- Who sees a tip (TIP-12): Directors always; the intake team (and so every case worker) during
-- its window; after that, while it has no case, every case worker; once attached, the case
-- workers assigned to any of its cases. Never one taking part in a case it is attached to (TEAM-11), unless assigned to it.
CREATE OR REPLACE FUNCTION mcm.can_see_inquiry(p_user uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1
          FROM mcm.inquiry i
          JOIN mcm.inquiry_type t ON t.id = i.type_id
         WHERE i.id = p_inquiry
           AND CASE
                   WHEN t.code IS DISTINCT FROM 'tip' THEN mcm.user_has_role(p_user, 'intake')
                   ELSE (mcm.user_has_role(p_user, 'director')
                         OR (mcm.user_has_role(p_user, 'intake') AND mcm.tip_in_window(i.id))
                         OR (mcm.user_has_role(p_user, 'case_worker')
                             AND (NOT EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = i.id)
                                  OR EXISTS (SELECT 1 FROM mcm.tip_case tc
                                              WHERE tc.inquiry_id = i.id AND mcm.can_see_case(p_user, tc.case_id)))))
                        AND NOT EXISTS (SELECT 1 FROM mcm.tip_case tc
                                         WHERE tc.inquiry_id = i.id AND mcm.is_case_participant(p_user, tc.case_id)
                                           AND NOT mcm.can_see_case(p_user, tc.case_id))
               END
           AND NOT mcm.inquiry_hidden_from(p_user, i.id))
$$;

-- Who changes a tip: as who sees it, except that once it is attached and out of its window a
-- case worker needs edit access to one of its cases (TIP-2, TIP-7).
CREATE OR REPLACE FUNCTION mcm.can_edit_inquiry(p_user uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_inquiry(p_user, p_inquiry)
       AND (mcm.user_has_role(p_user, 'director')
            OR mcm.tip_in_window(p_inquiry)
            OR NOT EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = p_inquiry)
            OR EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = p_inquiry AND mcm.can_edit_case(p_user, tc.case_id)))
$$;

-- Who may attach a tip to a case, or detach it from one (TIP-5, TIP-8): whoever sees the tip,
-- and then: a Director at any time; the intake team and case workers during the window, to any
-- case; after it, a case worker with edit access to that case. Never to a case the user takes part in, unless assigned to it.
CREATE FUNCTION mcm.can_attach_tip(p_user uuid, p_inquiry uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_inquiry(p_user, p_inquiry)
       AND (mcm.user_has_role(p_user, 'director')
            OR (mcm.user_has_role(p_user, 'intake') AND mcm.tip_in_window(p_inquiry))
            OR (mcm.user_has_role(p_user, 'case_worker') AND mcm.can_edit_case(p_user, p_case)))
       AND (NOT mcm.is_case_participant(p_user, p_case) OR mcm.can_see_case(p_user, p_case))
       -- A case about a protected person is shown in the lookup only as "contact a Director" (CASE-11).
       AND (mcm.can_see_case(p_user, p_case)
            OR NOT EXISTS (SELECT 1 FROM mcm.case_participant cp
                            WHERE cp.case_id = p_case AND cp.role = 'subject' AND mcm.is_team_person(cp.person_id)))
$$;

-- The new-tip alert (TIP-6), linked to the tip.
ALTER TABLE mcm.alert DROP CONSTRAINT alert_kind_check;
ALTER TABLE mcm.alert ADD CONSTRAINT alert_kind_check
    CHECK (kind IN ('access_change', 'access_lockout', 'second_factor_lockout', 'second_factor_reset', 'closure_request', 'new_tip'));
