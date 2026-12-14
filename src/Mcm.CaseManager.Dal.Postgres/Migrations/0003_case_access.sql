-- Cases and case assignments: the minimum needed for case-level access (CASE-8, SEC-2).
-- The rest of the case (categories, participants, status history, ...) is added in stage 8.
--
-- The table is `case_file` because CASE is a reserved word in SQL.

CREATE TABLE mcm.case_file (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    number        text NOT NULL UNIQUE,
    status        text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'closed')),
    opened_at     timestamptz NOT NULL,
    closed_at     timestamptz,
    back_entered  boolean NOT NULL DEFAULT false,
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid,
    CHECK ((status = 'closed') = (closed_at IS NOT NULL))
);
SELECT mcm.enable_standard_triggers('mcm.case_file');

-- Who may see a case. Removing someone ends the assignment instead of deleting it, so the case
-- shows who has worked on it and when (CASE-8).
CREATE TABLE mcm.case_assignment (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id      uuid NOT NULL REFERENCES mcm.case_file (id),
    user_id      uuid NOT NULL REFERENCES mcm.app_user (id),
    access       text NOT NULL CHECK (access IN ('edit', 'read')),
    is_lead      boolean NOT NULL DEFAULT false,
    assigned_at  timestamptz NOT NULL DEFAULT now(),
    ended_at     timestamptz,
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CHECK (NOT is_lead OR access = 'edit')
);
CREATE UNIQUE INDEX case_assignment_one_active_idx
    ON mcm.case_assignment (case_id, user_id) WHERE ended_at IS NULL;
CREATE UNIQUE INDEX case_assignment_one_lead_idx
    ON mcm.case_assignment (case_id) WHERE is_lead AND ended_at IS NULL;
CREATE INDEX case_assignment_user_idx ON mcm.case_assignment (user_id) WHERE ended_at IS NULL;
SELECT mcm.enable_standard_triggers('mcm.case_assignment');

-- The case-level access rule, in one place. Every query that returns case data filters with
-- these functions in SQL; nothing relies on the UI to hide rows (data-model.md "Conventions").
CREATE FUNCTION mcm.can_see_case(p_user uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.user_has_role(p_user, 'director')
        OR EXISTS (
            SELECT 1
              FROM mcm.case_assignment a
              JOIN mcm.app_user u ON u.id = a.user_id
             WHERE a.case_id = p_case
               AND a.user_id = p_user
               AND a.ended_at IS NULL
               AND u.status = 'active')
$$;

CREATE FUNCTION mcm.can_edit_case(p_user uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.user_has_role(p_user, 'director')
        OR EXISTS (
            SELECT 1
              FROM mcm.case_assignment a
              JOIN mcm.app_user u ON u.id = a.user_id
             WHERE a.case_id = p_case
               AND a.user_id = p_user
               AND a.access = 'edit'
               AND a.ended_at IS NULL
               AND u.status = 'active')
$$;
