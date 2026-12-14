-- Stage 5 (sixth part): incidents and reprimands (TEAM-26, TEAM-27), other milestones (TEAM-29)
-- and the member timeline (TEAM-28, TEAM-30, a query). data-model.md "Affiliations and the team
-- directory".

-- Kinds of incident or reprimand, Administrator-maintained (TEAM-26).
CREATE TABLE mcm.incident_type (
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
SELECT mcm.enable_standard_triggers('mcm.incident_type');

INSERT INTO mcm.incident_type (name, definition, sort_order) VALUES
    ('Incident', 'Something that happened that needs to be on record.', 1),
    ('Verbal warning', 'A warning given in conversation.', 2),
    ('Written reprimand', 'A reprimand given in writing.', 3),
    ('Suspension', 'A period during which the member does not volunteer or work for MCM.', 4),
    ('Other', 'Anything else; say what in the description.', 5);

-- An incident or reprimand (TEAM-26). Directors only, never their own; members don't see their
-- own (TEAM-27). The case link is for reference only: it shows the entry to nobody else.
-- Corrections are edits (the change log keeps the earlier text); nothing is deleted.
CREATE TABLE mcm.person_incident (
    id                uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id         uuid NOT NULL REFERENCES mcm.person (id),
    incident_type_id  uuid NOT NULL REFERENCES mcm.incident_type (id),
    occurred_on       date NOT NULL,
    description       text NOT NULL CHECK (btrim(description) <> ''),
    reported_by       text,
    action_taken      text,
    follow_up         text,
    status            text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'resolved')),
    resolved_on       date,
    informed_on       date,
    acknowledged_on   date,
    case_id           uuid REFERENCES mcm.case_file (id),
    created_at        timestamptz NOT NULL,
    created_by        uuid,
    updated_at        timestamptz NOT NULL,
    updated_by        uuid,
    CHECK ((status = 'resolved') = (resolved_on IS NOT NULL)),
    CHECK (resolved_on IS NULL OR resolved_on >= occurred_on),
    CHECK (informed_on IS NULL OR informed_on >= occurred_on),
    CHECK (acknowledged_on IS NULL OR acknowledged_on >= coalesce(informed_on, occurred_on))
);
CREATE INDEX person_incident_person_idx ON mcm.person_incident (person_id);
SELECT mcm.enable_standard_triggers('mcm.person_incident');

-- Nothing is deleted except under a retention policy (TEAM-27), which gets its own path.
REVOKE DELETE ON mcm.person_incident FROM mcm_app;

-- Kinds of milestone, Administrator-maintained (TEAM-29).
CREATE TABLE mcm.milestone_type (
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
SELECT mcm.enable_standard_triggers('mcm.milestone_type');

INSERT INTO mcm.milestone_type (name, definition, sort_order) VALUES
    ('Completed onboarding', 'Finished everything a new member does before taking on work.', 1),
    ('First case', 'First assignment to a case.', 2),
    ('Years of service', 'An anniversary of joining MCM.', 3),
    ('Recognition', 'An award or thanks worth remembering.', 4);

-- A milestone not captured elsewhere (TEAM-29). Directors record them; Directors and the person
-- see them (TEAM-30).
CREATE TABLE mcm.person_milestone (
    id                 uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id          uuid NOT NULL REFERENCES mcm.person (id),
    milestone_type_id  uuid NOT NULL REFERENCES mcm.milestone_type (id),
    occurred_on        date NOT NULL,
    note               text,
    recorded_by        uuid REFERENCES mcm.app_user (id),
    created_at         timestamptz NOT NULL,
    created_by         uuid,
    updated_at         timestamptz NOT NULL,
    updated_by         uuid
);
CREATE INDEX person_milestone_person_idx ON mcm.person_milestone (person_id);
SELECT mcm.enable_standard_triggers('mcm.person_milestone');

-- ---------------------------------------------------------------------------------------------
-- Files on incidents (TEAM-26): a fourth kind of team record, Directors only, never their own.
-- ---------------------------------------------------------------------------------------------
DO $$
DECLARE
    c text;
BEGIN
    SELECT conname INTO c
      FROM pg_constraint
     WHERE conrelid = 'mcm.document_link'::regclass AND contype = 'c'
       AND pg_get_constraintdef(oid) LIKE '%team_kind%' AND pg_get_constraintdef(oid) LIKE '%reference%';
    EXECUTE format('ALTER TABLE mcm.document_link DROP CONSTRAINT %I', c);
END
$$;

ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_team_kind CHECK (team_kind IN ('training', 'screening', 'reference', 'incident'));

CREATE OR REPLACE FUNCTION mcm.team_record_person(p_kind text, p_id uuid)
RETURNS uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'training' THEN (SELECT t.person_id FROM mcm.person_training t WHERE t.id = p_id)
               WHEN 'screening' THEN (SELECT s.person_id FROM mcm.person_screening s WHERE s.id = p_id)
               WHEN 'reference' THEN (SELECT r.person_id FROM mcm.person_reference r WHERE r.id = p_id)
               WHEN 'incident' THEN (SELECT i.person_id FROM mcm.person_incident i WHERE i.id = p_id)
           END
$$;

CREATE OR REPLACE FUNCTION mcm.team_record_label(p_kind text, p_id uuid)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'training' THEN (SELECT tt.name FROM mcm.person_training t JOIN mcm.training_type tt ON tt.id = t.training_type_id WHERE t.id = p_id)
               WHEN 'screening' THEN (SELECT st.name FROM mcm.person_screening s JOIN mcm.screening_type st ON st.id = s.screening_type_id WHERE s.id = p_id)
               WHEN 'reference' THEN (SELECT 'Reference from ' || r.referee_name FROM mcm.person_reference r WHERE r.id = p_id)
               WHEN 'incident' THEN (SELECT it.name || ', ' || to_char(i.occurred_on, 'YYYY-MM-DD')
                                       FROM mcm.person_incident i JOIN mcm.incident_type it ON it.id = i.incident_type_id WHERE i.id = p_id)
           END
           || ' · ' ||
           (SELECT concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, ''))
              FROM mcm.person p WHERE p.id = mcm.team_record_person(p_kind, p_id))
$$;

-- can_see_team_record (0012) already gives every kind but training to Directors, never their own.

-- An incident with files is kept even on the retention path, so its files are never orphaned.
CREATE TRIGGER person_incident_keep_files BEFORE DELETE ON mcm.person_incident
    FOR EACH ROW EXECUTE FUNCTION mcm.team_record_keep_files('incident');

-- Who sees a person's milestones: as their trainings, Directors and the person (TEAM-30).
CREATE FUNCTION mcm.can_see_milestones(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_training_details(p_user, p_person)
$$;
