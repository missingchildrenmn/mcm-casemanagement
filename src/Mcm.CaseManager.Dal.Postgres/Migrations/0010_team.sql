-- Stage 5 (third part): affiliations (PER-12), skills and the team directory (TEAM-1 to TEAM-5),
-- and protected client history (TEAM-8 to TEAM-12).
-- data-model.md "Affiliations and the team directory" and "Protected people".

-- ---------------------------------------------------------------------------------------------
-- Positions (affiliation types). "Team" types put a person in the team directory and protect
-- their client history. Administrator-maintained (ADM-1).
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.affiliation_type (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition  text,
    is_team     boolean NOT NULL DEFAULT true,
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.affiliation_type');

INSERT INTO mcm.affiliation_type (name, definition, sort_order) VALUES
    ('Volunteer', 'Volunteers with MCM.', 1),
    ('Staff', 'Paid staff.', 2),
    ('Board member', 'Serves on the board.', 3),
    ('Family Support Person', 'Supports families through a case.', 4);

-- A person's affiliations with MCM, any number, overlapping or in sequence (PER-12).
CREATE TABLE mcm.person_affiliation (
    id                   uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id            uuid NOT NULL REFERENCES mcm.person (id),
    affiliation_type_id  uuid NOT NULL REFERENCES mcm.affiliation_type (id),
    started_on           date,
    ended_on             date,
    notes                text,
    created_at           timestamptz NOT NULL,
    created_by           uuid,
    updated_at           timestamptz NOT NULL,
    updated_by           uuid,
    CHECK (ended_on IS NULL OR started_on IS NULL OR ended_on >= started_on)
);
CREATE INDEX person_affiliation_person_idx ON mcm.person_affiliation (person_id);
SELECT mcm.enable_standard_triggers('mcm.person_affiliation');

-- Skills (TEAM-4), Administrator-maintained, with a definition each.
CREATE TABLE mcm.skill (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition  text,
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.skill');

INSERT INTO mcm.skill (name, definition, sort_order) VALUES
    ('Research', 'Online and records research.', 1),
    ('Social work background', 'Training or work experience in social work.', 2),
    ('Law enforcement background', 'Past work in law enforcement.', 3),
    ('Graphic design', 'Can make flyers and posters.', 4);

CREATE TABLE mcm.person_skill (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    skill_id    uuid NOT NULL REFERENCES mcm.skill (id),
    note        text,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    UNIQUE (person_id, skill_id)
);
SELECT mcm.enable_standard_triggers('mcm.person_skill');

-- A position someone has held stays a team position, so nobody's protection can be lifted by
-- editing the list (TEAM-12). The data layer gives the friendly refusal; this is the backstop.
CREATE FUNCTION mcm.affiliation_type_keep_team()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF OLD.is_team AND NOT NEW.is_team
       AND EXISTS (SELECT 1 FROM mcm.person_affiliation a WHERE a.affiliation_type_id = OLD.id) THEN
        RAISE EXCEPTION 'Someone has held this team position, so it stays a team position: their history stays protected.'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER affiliation_type_keep_team
    BEFORE UPDATE OF is_team ON mcm.affiliation_type
    FOR EACH ROW EXECUTE FUNCTION mcm.affiliation_type_keep_team();

-- A user's own person record is mcm.app_user.person_id (0004), used for "nobody sees their
-- own file" (TEAM-11).

-- ---------------------------------------------------------------------------------------------
-- Protection (TEAM-8 to TEAM-12). Computed from affiliations every time, never a stored flag.
-- ---------------------------------------------------------------------------------------------

-- Anyone who has ever had a team affiliation, current or past (TEAM-8, TEAM-12).
CREATE FUNCTION mcm.is_team_person(p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.person_affiliation a
          JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id
         WHERE a.person_id = p_person AND t.is_team)
$$;

-- Whether a user may see what is recorded about a person as a client (their date of birth,
-- notes, aliases, tasks and files), beyond the directory details everyone may see. A team
-- member's client side is for Directors only (TEAM-8, TEAM-9), and nobody sees their own
-- (TEAM-11).
CREATE FUNCTION mcm.can_see_client_data(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT p_person IS NOT NULL
       AND mcm.user_has_role(p_user, 'intake')
       AND p_person IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
       AND (mcm.user_has_role(p_user, 'director') OR NOT mcm.is_team_person(p_person))
$$;

-- Changing a person's record needs the same: a team member's record is kept by Directors.
CREATE OR REPLACE FUNCTION mcm.can_edit_person(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_client_data(p_user, p_person)
$$;

-- An inquiry about or from a team member is protected (TEAM-8): only Directors see it, plus
-- the intake team member who recorded it, so they can finish handling it (TEAM-10). Nobody
-- sees an inquiry they are part of themselves (TEAM-11). Users assigned to a case see its
-- inquiries once inquiries are attached to cases (stage 9).
CREATE FUNCTION mcm.inquiry_hidden_from(p_user uuid, p_inquiry uuid)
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
            AND NOT EXISTS (SELECT 1 FROM mcm.inquiry i WHERE i.id = p_inquiry AND i.recorded_by = p_user))
$$;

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
                   ELSE mcm.user_has_role(p_user, 'director')
                        OR (mcm.user_has_role(p_user, 'intake')
                            AND now() < i.recorded_at + make_interval(hours => mcm.tip_window_hours()))
                        OR mcm.user_has_role(p_user, 'case_worker')
               END
           AND NOT mcm.inquiry_hidden_from(p_user, i.id))
$$;

-- Tasks and files on a person follow the client-side rule, not just "can see the person". The
-- user who does a task keeps it when its person becomes protected, so it isn't orphaned, as the
-- recorder keeps an inquiry (TEAM-10); never on their own record (TEAM-11).
CREATE OR REPLACE FUNCTION mcm.can_see_link(p_user uuid, p_person uuid, p_inquiry uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN p_case IS NOT NULL THEN mcm.can_see_case(p_user, p_case)
               WHEN p_inquiry IS NOT NULL THEN mcm.can_see_inquiry(p_user, p_inquiry)
               WHEN p_person IS NOT NULL THEN mcm.can_see_client_data(p_user, p_person)
               ELSE false
           END
$$;

CREATE OR REPLACE FUNCTION mcm.can_see_task(p_user uuid, p_task uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1
          FROM mcm.task t
         WHERE t.id = p_task
           AND CASE
                   WHEN t.case_id IS NOT NULL THEN mcm.can_see_case(p_user, t.case_id)
                   WHEN t.inquiry_id IS NOT NULL THEN mcm.can_see_inquiry(p_user, t.inquiry_id)
                   WHEN t.person_id IS NOT NULL THEN mcm.can_see_client_data(p_user, t.person_id)
                        OR (t.owner_user_id = p_user
                            AND mcm.user_has_role(p_user, 'intake')
                            AND t.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user))
                   ELSE t.owner_user_id = p_user OR t.created_by_user = p_user
                        OR mcm.user_has_role(p_user, 'director')
               END)
$$;
