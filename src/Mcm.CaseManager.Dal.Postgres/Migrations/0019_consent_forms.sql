-- Stage 8d (first part): signed consent forms (PER-9, CASE-20, CASE-21, CASE-27, CASE-28).
-- data-model.md "consent" and "service_needing_consent".

-- ---------------------------------------------------------------------------------------------
-- The services that need signed consent (CASE-27): an Administrator-maintained list. Activity
-- types (and, with publicity, publicity types) can name the service they belong to.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.consent_service (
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
SELECT mcm.enable_standard_triggers('mcm.consent_service');

INSERT INTO mcm.consent_service (name, sort_order, definition) VALUES
    ('Search assistance', 1, 'MCM volunteers helping to look for the missing person.'),
    ('Flyers and posters', 2, 'Printed or electronic flyers and posters about the case.'),
    ('Alerts', 3, 'Alerts sent out about the case.'),
    ('Social media', 4, 'MCM content about the case posted on social media.');

ALTER TABLE mcm.activity_type ADD COLUMN consent_service_id uuid REFERENCES mcm.consent_service (id);

-- Search assistance as an activity, so the rule has something to hold (CASE-28).
INSERT INTO mcm.activity_type (name, sort_order, definition, consent_service_id)
SELECT 'Search assistance', 7, 'Volunteers helping to look for the missing person. Needs a signed consent form.', s.id
  FROM mcm.consent_service s WHERE s.name = 'Search assistance'
    ON CONFLICT (name) DO UPDATE SET consent_service_id = EXCLUDED.consent_service_id
    WHERE mcm.activity_type.consent_service_id IS NULL;

-- ---------------------------------------------------------------------------------------------
-- Consent forms (PER-9). A form is for one subject of the case and is signed by someone with
-- authority for them. It never expires; it stops counting when withdrawn. Never deleted.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.consent (
    id                  uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id             uuid NOT NULL REFERENCES mcm.case_file (id),
    subject_person_id   uuid NOT NULL REFERENCES mcm.person (id),
    signed_by_person_id uuid NOT NULL REFERENCES mcm.person (id),
    authority           text NOT NULL CHECK (authority IN
                            ('parent', 'guardianship', 'conservatorship', 'power_of_attorney', 'court_order', 'other')),
    authority_note      text,
    signed_on           date NOT NULL,
    notes               text,
    recorded_by         uuid REFERENCES mcm.app_user (id),
    verified_by         uuid REFERENCES mcm.app_user (id),
    verified_at         timestamptz,
    -- Checked as an adult's form, with the legal documents (CASE-20): a check made while the
    -- person counted as a minor doesn't carry over if they turn out to be an adult.
    verified_as_adult   boolean NOT NULL DEFAULT false,
    withdrawn_at        timestamptz,
    withdrawn_by        uuid REFERENCES mcm.app_user (id),
    withdrawal_note     text,
    created_at          timestamptz NOT NULL,
    created_by          uuid,
    updated_at          timestamptz NOT NULL,
    updated_by          uuid,
    CHECK ((verified_by IS NULL) = (verified_at IS NULL)),
    CHECK (verified_by IS NOT NULL OR NOT verified_as_adult),
    CHECK (withdrawn_at IS NOT NULL OR (withdrawn_by IS NULL AND withdrawal_note IS NULL)),
    CHECK (authority <> 'other' OR btrim(coalesce(authority_note, '')) <> '')
);
CREATE INDEX consent_case_idx ON mcm.consent (case_id);
SELECT mcm.enable_standard_triggers('mcm.consent');
REVOKE DELETE ON mcm.consent FROM mcm_app;

-- The services a form covers (CASE-27).
CREATE TABLE mcm.consent_covered_service (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    consent_id  uuid NOT NULL REFERENCES mcm.consent (id),
    service_id  uuid NOT NULL REFERENCES mcm.consent_service (id),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    UNIQUE (consent_id, service_id)
);
SELECT mcm.enable_standard_triggers('mcm.consent_covered_service');

-- Whether a case subject is an adult (CASE-18): worked out from the birth date, or a birth year
-- more than 18 years back, as of the day they went missing (or the case opened); otherwise the
-- age group set by hand. The same rule as AgeGroupRules.WorkOut.
CREATE FUNCTION mcm.subject_is_adult(p_case uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce(bool_or(CASE
               WHEN p.birth_date IS NOT NULL THEN extract(year FROM age(x.on_date, p.birth_date)) >= 18
               WHEN p.birth_year IS NOT NULL AND extract(year FROM x.on_date) - p.birth_year <> 18
                   THEN extract(year FROM x.on_date) - p.birth_year > 18
               ELSE cp.age_group = 'adult'
           END), false)
      FROM mcm.case_participant cp
      JOIN mcm.person p ON p.id = cp.person_id
      JOIN mcm.case_file c ON c.id = cp.case_id
     CROSS JOIN LATERAL (SELECT coalesce(c.missing_since, (c.opened_at AT TIME ZONE 'America/Chicago')::date) AS on_date) x
     WHERE cp.case_id = p_case AND cp.person_id = p_person AND cp.role = 'subject'
$$;

-- Whether a consent form counts (CASE-28): not withdrawn, its person still a subject of the case;
-- and for an adult subject (CASE-20)
-- signed under a legal authority (not as a parent), with at least one document attached and
-- checked by someone at MCM.
CREATE FUNCTION mcm.consent_is_current(p_consent uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((
        SELECT k.withdrawn_at IS NULL
               AND EXISTS (SELECT 1 FROM mcm.case_participant cp
                            WHERE cp.case_id = k.case_id AND cp.person_id = k.subject_person_id AND cp.role = 'subject')
               AND (NOT mcm.subject_is_adult(k.case_id, k.subject_person_id)
                    OR (k.authority <> 'parent' AND k.verified_by IS NOT NULL AND k.verified_as_adult
                        AND EXISTS (SELECT 1 FROM mcm.document_link l WHERE l.team_kind = 'consent' AND l.team_record_id = k.id)))
          FROM mcm.consent k WHERE k.id = p_consent), false)
$$;

-- Whether a current consent form on the case covers the service (CASE-28).
CREATE FUNCTION mcm.case_has_consent(p_case uuid, p_service uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.consent k
          JOIN mcm.consent_covered_service s ON s.consent_id = k.id AND s.service_id = p_service
         WHERE k.case_id = p_case AND mcm.consent_is_current(k.id))
$$;

-- ---------------------------------------------------------------------------------------------
-- Files on consent forms: the signed form and, for an adult, the legal documents behind the
-- signer's authority (CASE-20). They use the record-file columns the team records use, so a
-- file on a form stays only there; they are seen and added with the case.
-- ---------------------------------------------------------------------------------------------
ALTER TABLE mcm.document_link DROP CONSTRAINT document_link_team_kind;
ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_team_kind CHECK (team_kind IN ('training', 'screening', 'reference', 'incident', 'consent'));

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
               WHEN 'consent' THEN (SELECT k.subject_person_id FROM mcm.consent k WHERE k.id = p_id)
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
               WHEN 'consent' THEN (SELECT 'Consent form, case ' || c.number || ', signed ' || to_char(k.signed_on, 'YYYY-MM-DD')
                                      FROM mcm.consent k JOIN mcm.case_file c ON c.id = k.case_id WHERE k.id = p_id)
           END
           || ' · ' ||
           (SELECT concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, ''))
              FROM mcm.person p WHERE p.id = mcm.team_record_person(p_kind, p_id))
$$;

-- A consent form's files are seen by whoever sees the case; the team records keep their rules.
CREATE OR REPLACE FUNCTION mcm.can_see_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN p_kind = 'consent'
                THEN coalesce((SELECT mcm.can_see_case(p_user, k.case_id) FROM mcm.consent k WHERE k.id = p_id), false)
                ELSE coalesce((
                    SELECT CASE p_kind
                               WHEN 'training' THEN mcm.can_see_training_details(p_user, x.person_id)
                               ELSE mcm.user_has_role(p_user, 'director')
                                    AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
                           END
                      FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
                     WHERE x.person_id IS NOT NULL), false)
           END
$$;

-- Files are added to a consent form by whoever may change the case, until it is withdrawn.
CREATE OR REPLACE FUNCTION mcm.can_edit_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN p_kind = 'consent'
                THEN coalesce((SELECT k.withdrawn_at IS NULL AND mcm.can_edit_case(p_user, k.case_id)
                                 FROM mcm.consent k WHERE k.id = p_id), false)
                ELSE coalesce((
                    SELECT mcm.user_has_role(p_user, 'director')
                           AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
                      FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
                     WHERE x.person_id IS NOT NULL), false)
           END
$$;
