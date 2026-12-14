-- Stage 8 (second part): who takes part in a case, the missing-person profile, external
-- references and adult or minor (CASE-4 to CASE-6, CASE-18, CASE-31, HOME-3, TEAM-7, TEAM-11).
-- data-model.md "People" and "Cases".

-- A person's role on a case: MCM's "Contact-Case Role" table (CASE-4). A standing relationship
-- between people lives elsewhere (PER-7, stage 11). One row per person and role; removing a
-- participant deletes the row, and the change log keeps it.
CREATE TABLE mcm.case_participant (
    id                 uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id            uuid NOT NULL REFERENCES mcm.case_file (id),
    person_id          uuid NOT NULL REFERENCES mcm.person (id),
    role               text NOT NULL CHECK (role IN ('subject', 'reporting_party', 'parent_guardian', 'relative',
                                                     'friend', 'law_enforcement', 'other')),
    from_on            date,
    to_on              date,
    notes              text,
    -- Tips about the case go to this person (CASE-31); on by default for a law-enforcement contact.
    is_tip_contact     boolean NOT NULL DEFAULT false,
    -- Adult or minor set by hand, only for a subject whose age can't be worked out (CASE-18).
    age_group          text CHECK (age_group IN ('adult', 'minor')),
    age_group_reason   text,
    age_group_set_by   uuid REFERENCES mcm.app_user (id),
    age_group_set_at   timestamptz,
    created_at         timestamptz NOT NULL,
    created_by         uuid,
    updated_at         timestamptz NOT NULL,
    updated_by         uuid,
    UNIQUE (case_id, person_id, role),
    CHECK (to_on IS NULL OR from_on IS NULL OR to_on >= from_on),
    CHECK (age_group IS NULL OR role = 'subject'),
    CHECK ((age_group IS NULL) = (age_group_reason IS NULL))
);
CREATE INDEX case_participant_person_idx ON mcm.case_participant (person_id);
SELECT mcm.enable_standard_triggers('mcm.case_participant');

-- The missing-person profile (CASE-5): one per subject of a case, since last seen and the
-- circumstances belong to one disappearance. A second case about the same person starts from the
-- description in the first. Photos are files linked to the person.
CREATE TABLE mcm.missing_person_profile (
    id                       uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id                  uuid NOT NULL REFERENCES mcm.case_file (id),
    person_id                uuid NOT NULL REFERENCES mcm.person (id),
    height                   text,
    weight                   text,
    build                    text,
    hair                     text,
    eyes                     text,
    distinguishing_features  text,
    risk_notes               text,
    last_seen_at             timestamptz,
    last_seen_location       text,
    circumstances            text,
    created_at               timestamptz NOT NULL,
    created_by               uuid,
    updated_at               timestamptz NOT NULL,
    updated_by               uuid,
    UNIQUE (case_id, person_id)
);
CREATE INDEX missing_person_profile_person_idx ON mcm.missing_person_profile (person_id);
SELECT mcm.enable_standard_triggers('mcm.missing_person_profile');

-- Numbers other agencies use for the case (CASE-6). The law-enforcement report number is matched
-- against inquiries' police case numbers (INQ-11) ignoring spaces, dashes and letter case.
CREATE TABLE mcm.external_reference (
    id                 uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id            uuid NOT NULL REFERENCES mcm.case_file (id),
    kind               text NOT NULL CHECK (kind IN ('law_enforcement', 'ncic', 'ncmec', 'namus', 'other')),
    agency             text,
    reference_number   text NOT NULL CHECK (btrim(reference_number) <> '' AND char_length(reference_number) <= 100),
    match_key          text GENERATED ALWAYS AS (lower(regexp_replace(reference_number, '[\s-]', '', 'g'))) STORED,
    notes              text,
    created_at         timestamptz NOT NULL,
    created_by         uuid,
    updated_at         timestamptz NOT NULL,
    updated_by         uuid
);
CREATE INDEX external_reference_case_idx ON mcm.external_reference (case_id);
CREATE INDEX external_reference_match_idx ON mcm.external_reference (match_key);
SELECT mcm.enable_standard_triggers('mcm.external_reference');

-- Nobody sees their own file (TEAM-11): a participant sees the case only when a Director has
-- assigned them to it; that includes Directors. A participation that has ended still counts: it
-- is still their file.
CREATE FUNCTION mcm.is_case_participant(p_user uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.case_participant cp
          JOIN mcm.app_user u ON u.person_id = cp.person_id
         WHERE cp.case_id = p_case AND u.id = p_user)
$$;

CREATE OR REPLACE FUNCTION mcm.can_see_case(p_user uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
               SELECT 1
                 FROM mcm.case_assignment a
                 JOIN mcm.app_user u ON u.id = a.user_id
                WHERE a.case_id = p_case
                  AND a.user_id = p_user
                  AND a.ended_at IS NULL
                  AND u.status = 'active')
        OR (mcm.user_has_role(p_user, 'director') AND NOT mcm.is_case_participant(p_user, p_case))
$$;

CREATE OR REPLACE FUNCTION mcm.can_edit_case(p_user uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
               SELECT 1
                 FROM mcm.case_assignment a
                 JOIN mcm.app_user u ON u.id = a.user_id
                WHERE a.case_id = p_case
                  AND a.user_id = p_user
                  AND a.access = 'edit'
                  AND a.ended_at IS NULL
                  AND u.status = 'active')
        OR (mcm.user_has_role(p_user, 'director') AND NOT mcm.is_case_participant(p_user, p_case))
$$;
