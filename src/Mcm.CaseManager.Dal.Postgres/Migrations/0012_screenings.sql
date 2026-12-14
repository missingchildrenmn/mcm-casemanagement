-- Stage 5 (fifth part): screenings (TEAM-17 to TEAM-20), reference letters (TEAM-22, TEAM-23)
-- and files on team records: certificate copies (TEAM-13), screening results and reference
-- letters. data-model.md "Affiliations and the team directory".

-- Screening types (background checks on MCM's own team members), Administrator-maintained, each
-- with an optional validity period: blank until MCM's policy sets it (TEAM-19). None is marked
-- required until MCM decides; until then the overview flags only someone with no screening.
CREATE TABLE mcm.screening_type (
    id               uuid PRIMARY KEY DEFAULT uuidv7(),
    name             text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition       text,
    validity_months  integer CHECK (validity_months IS NULL OR validity_months BETWEEN 1 AND 240),
    -- Every team member is expected to have it: the overview flags it as missing (TEAM-20).
    required         boolean NOT NULL DEFAULT false,
    sort_order       integer NOT NULL DEFAULT 100,
    retired          boolean NOT NULL DEFAULT false,
    created_at       timestamptz NOT NULL,
    created_by       uuid,
    updated_at       timestamptz NOT NULL,
    updated_by       uuid
);
SELECT mcm.enable_standard_triggers('mcm.screening_type');

INSERT INTO mcm.screening_type (name, definition, sort_order) VALUES
    ('Criminal background check', 'A state criminal history check.', 1),
    ('Child abuse registry check', 'A check of the child abuse and neglect registry.', 2),
    ('Sex offender registry check', 'A check of the predatory offender registry.', 3);

-- A screening of a team member (TEAM-17). Directors only (TEAM-18). The expiry follows the type's
-- validity; a Director may set another date, with a reason (TEAM-19).
CREATE TABLE mcm.person_screening (
    id                 uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id          uuid NOT NULL REFERENCES mcm.person (id),
    screening_type_id  uuid NOT NULL REFERENCES mcm.screening_type (id),
    provider           text,
    requested_on       date,
    completed_on       date,
    status             text NOT NULL DEFAULT 'pending'
                       CHECK (status IN ('pending', 'cleared', 'needs_review', 'expired')),
    expires_on         date,
    expiry_reason      text,
    notes              text,
    created_at         timestamptz NOT NULL,
    created_by         uuid,
    updated_at         timestamptz NOT NULL,
    updated_by         uuid,
    CHECK (completed_on IS NULL OR requested_on IS NULL OR completed_on >= requested_on),
    CHECK (expires_on IS NULL OR completed_on IS NULL OR expires_on >= completed_on)
);
CREATE INDEX person_screening_person_idx ON mcm.person_screening (person_id);
SELECT mcm.enable_standard_triggers('mcm.person_screening');

-- Reference letters (TEAM-22). Directors only.
CREATE TABLE mcm.person_reference (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id     uuid NOT NULL REFERENCES mcm.person (id),
    referee_name  text NOT NULL CHECK (btrim(referee_name) <> ''),
    relationship  text,
    contact       text,
    received_on   date,
    checked_by    uuid REFERENCES mcm.app_user (id),
    checked_on    date,
    notes         text,
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid
);
CREATE INDEX person_reference_person_idx ON mcm.person_reference (person_id);
SELECT mcm.enable_standard_triggers('mcm.person_reference');

-- TEAM-23: how many references each team member is expected to have. Set by the Administrator.
INSERT INTO mcm.setting (name, value) VALUES ('expected_references', '2');

-- ---------------------------------------------------------------------------------------------
-- Files on team records: a document can be linked to a training (the certificate copy), a
-- screening (the result) or a reference (the letter). Such a link is the document's only one.
-- ---------------------------------------------------------------------------------------------
ALTER TABLE mcm.document_link
    ADD COLUMN team_kind text CHECK (team_kind IN ('training', 'screening', 'reference')),
    ADD COLUMN team_record_id uuid,
    ADD CONSTRAINT document_link_team_pair CHECK ((team_kind IS NULL) = (team_record_id IS NULL));

DO $$
DECLARE
    c text;
BEGIN
    SELECT conname INTO c
      FROM pg_constraint
     WHERE conrelid = 'mcm.document_link'::regclass AND contype = 'c'
       AND pg_get_constraintdef(oid) LIKE '%num_nonnulls%';
    EXECUTE format('ALTER TABLE mcm.document_link DROP CONSTRAINT %I', c);
END
$$;

ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_one_record CHECK (num_nonnulls(person_id, inquiry_id, case_id, team_record_id) = 1);

DROP INDEX mcm.document_link_unique_idx;
CREATE UNIQUE INDEX document_link_unique_idx
    ON mcm.document_link (document_id, coalesce(person_id, inquiry_id, case_id, team_record_id));
CREATE INDEX document_link_team_idx ON mcm.document_link (team_record_id);

-- The person a team record belongs to, or null if there is no such record.
CREATE FUNCTION mcm.team_record_person(p_kind text, p_id uuid)
RETURNS uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'training' THEN (SELECT t.person_id FROM mcm.person_training t WHERE t.id = p_id)
               WHEN 'screening' THEN (SELECT s.person_id FROM mcm.person_screening s WHERE s.id = p_id)
               WHEN 'reference' THEN (SELECT r.person_id FROM mcm.person_reference r WHERE r.id = p_id)
           END
$$;

-- Who sees a team record and its files: a training's, Directors and the person (TEAM-14); a
-- screening's or a reference's, Directors only, never their own (TEAM-18, TEAM-22, TEAM-11).
CREATE FUNCTION mcm.can_see_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((
        SELECT CASE p_kind
                   WHEN 'training' THEN mcm.can_see_training_details(p_user, x.person_id)
                   ELSE mcm.user_has_role(p_user, 'director')
                        AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
               END
          FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
         WHERE x.person_id IS NOT NULL), false)
$$;

-- Who adds files to a team record: Directors, never on their own record.
CREATE FUNCTION mcm.can_edit_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((
        SELECT mcm.user_has_role(p_user, 'director')
               AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
          FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
         WHERE x.person_id IS NOT NULL), false)
$$;

-- What a team record is called, for file links: "Mandated reporter · Ann Example".
CREATE FUNCTION mcm.team_record_label(p_kind text, p_id uuid)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'training' THEN (SELECT tt.name FROM mcm.person_training t JOIN mcm.training_type tt ON tt.id = t.training_type_id WHERE t.id = p_id)
               WHEN 'screening' THEN (SELECT st.name FROM mcm.person_screening s JOIN mcm.screening_type st ON st.id = s.screening_type_id WHERE s.id = p_id)
               WHEN 'reference' THEN (SELECT 'Reference from ' || r.referee_name FROM mcm.person_reference r WHERE r.id = p_id)
           END
           || ' · ' ||
           (SELECT concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, ''))
              FROM mcm.person p WHERE p.id = mcm.team_record_person(p_kind, p_id))
$$;

-- A document is visible to someone who can see at least one record it is linked to.
CREATE OR REPLACE FUNCTION mcm.can_see_document(p_user uuid, p_document uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.document_link l
         WHERE l.document_id = p_document
           AND CASE WHEN l.team_record_id IS NOT NULL THEN mcm.can_see_team_record(p_user, l.team_kind, l.team_record_id)
                    ELSE mcm.can_see_link(p_user, l.person_id, l.inquiry_id, l.case_id) END)
$$;

-- A file on a team record is changed only by those who may add files to it.
CREATE OR REPLACE FUNCTION mcm.can_edit_document(p_user uuid, p_document uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_document(p_user, p_document)
       AND NOT EXISTS (
            SELECT 1 FROM mcm.document_link l
             WHERE l.document_id = p_document AND l.team_record_id IS NOT NULL
               AND NOT mcm.can_edit_team_record(p_user, l.team_kind, l.team_record_id))
$$;

-- A screening's standing for the overview: pending, needs review, current, expiring, expired.
CREATE FUNCTION mcm.screening_standing(p_status text, p_expires_on date)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN p_status = 'pending' THEN 'pending'
               WHEN p_status = 'needs_review' THEN 'needs_review'
               WHEN p_status = 'expired' THEN 'expired'
               ELSE mcm.training_status(p_expires_on)
           END
$$;

-- A link to a team record must name one that exists; the data layer checks who may add it.
CREATE FUNCTION mcm.document_link_check_team()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.team_record_id IS NOT NULL AND mcm.team_record_person(NEW.team_kind, NEW.team_record_id) IS NULL THEN
        RAISE EXCEPTION 'That record doesn''t exist.' USING ERRCODE = 'foreign_key_violation';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER document_link_check_team
    BEFORE INSERT OR UPDATE OF team_kind, team_record_id ON mcm.document_link
    FOR EACH ROW EXECUTE FUNCTION mcm.document_link_check_team();

-- A team record with files is kept: its files would otherwise be linked to nothing and seen by
-- nobody (files are never deleted, DOC-4). The data layer gives the friendly refusal.
CREATE FUNCTION mcm.team_record_keep_files()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM mcm.document_link l WHERE l.team_record_id = OLD.id AND l.team_kind = TG_ARGV[0]) THEN
        RAISE EXCEPTION 'This record has files, so it is kept.' USING ERRCODE = 'restrict_violation';
    END IF;
    RETURN OLD;
END
$$;

CREATE TRIGGER person_training_keep_files BEFORE DELETE ON mcm.person_training
    FOR EACH ROW EXECUTE FUNCTION mcm.team_record_keep_files('training');
CREATE TRIGGER person_screening_keep_files BEFORE DELETE ON mcm.person_screening
    FOR EACH ROW EXECUTE FUNCTION mcm.team_record_keep_files('screening');
CREATE TRIGGER person_reference_keep_files BEFORE DELETE ON mcm.person_reference
    FOR EACH ROW EXECUTE FUNCTION mcm.team_record_keep_files('reference');