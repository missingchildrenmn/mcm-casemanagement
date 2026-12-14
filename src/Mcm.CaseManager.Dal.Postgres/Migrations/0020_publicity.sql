-- Stage 8d (second part): publicity records (CASE-19, CASE-29) and take-down tasks (CASE-30).
-- data-model.md "publicity".

-- ---------------------------------------------------------------------------------------------
-- Publicity types: an Administrator-maintained list. A type can name the service needing
-- signed consent it belongs to (CASE-27); "Shared public information" names none (CASE-29).
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.publicity_type (
    id                  uuid PRIMARY KEY DEFAULT uuidv7(),
    name                text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition          text,
    sort_order          integer NOT NULL DEFAULT 100,
    retired             boolean NOT NULL DEFAULT false,
    consent_service_id  uuid REFERENCES mcm.consent_service (id),
    -- Shared public information: the record keeps its source, a link or a copy (CASE-29).
    is_public_information boolean NOT NULL DEFAULT false,
    created_at          timestamptz NOT NULL,
    created_by          uuid,
    updated_at          timestamptz NOT NULL,
    updated_by          uuid
);
SELECT mcm.enable_standard_triggers('mcm.publicity_type');

INSERT INTO mcm.publicity_type (name, sort_order, definition, consent_service_id, is_public_information)
SELECT v.name, v.sort_order, v.definition, (SELECT s.id FROM mcm.consent_service s WHERE s.name = v.service),
       v.name = 'Shared public information'
  FROM (VALUES
        ('Poster or flyer', 1, 'A printed or electronic poster or flyer about the case.', 'Flyers and posters'),
        ('Alert', 2, 'An alert sent out about the case.', 'Alerts'),
        ('Social media post', 3, 'MCM content about the case posted on social media.', 'Social media'),
        ('Press release', 4, 'A press release by MCM about the case.', NULL),
        ('Shared public information', 5, 'Reliable public information shared as it is, such as a news story or a law-enforcement press release. Needs no consent (CASE-29).', NULL),
        ('Other', 99, NULL, NULL)) AS v (name, sort_order, definition, service);

-- ---------------------------------------------------------------------------------------------
-- Publicity about a case (CASE-19): where and when it ran, when it ended (set when it is taken
-- down), who approved it. Shared public information records its source (CASE-29). Copies are
-- files on the record (the record-file columns, like consent forms). Never deleted.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.publicity (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id       uuid NOT NULL REFERENCES mcm.case_file (id),
    type_id       uuid NOT NULL REFERENCES mcm.publicity_type (id),
    where_ran     text,
    started_on    date NOT NULL,
    ended_on      date,
    approved_by   uuid REFERENCES mcm.app_user (id),
    approved_at   timestamptz,
    source        text,
    notes         text,
    recorded_by   uuid REFERENCES mcm.app_user (id),
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid,
    CHECK (ended_on IS NULL OR ended_on >= started_on),
    CHECK ((approved_by IS NULL) = (approved_at IS NULL))
);
CREATE INDEX publicity_case_idx ON mcm.publicity (case_id);
SELECT mcm.enable_standard_triggers('mcm.publicity');
REVOKE DELETE ON mcm.publicity FROM mcm_app;

-- A take-down task (CASE-30) is a case task that names the publicity to take down; completing
-- it records the publicity's end date.
ALTER TABLE mcm.task ADD COLUMN publicity_id uuid REFERENCES mcm.publicity (id),
    -- A task to stop a service done as activities (search assistance), for the same rule.
    ADD COLUMN stop_service_id uuid REFERENCES mcm.consent_service (id),
    ADD CONSTRAINT task_publicity_on_case CHECK (publicity_id IS NULL OR case_id IS NOT NULL),
    ADD CONSTRAINT task_stop_on_case CHECK (stop_service_id IS NULL OR (case_id IS NOT NULL AND publicity_id IS NULL));
CREATE INDEX task_publicity_idx ON mcm.task (publicity_id);

-- ---------------------------------------------------------------------------------------------
-- Files on publicity: the copies (CASE-19), seen with the case.
-- ---------------------------------------------------------------------------------------------
ALTER TABLE mcm.document_link DROP CONSTRAINT document_link_team_kind;
ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_team_kind CHECK (team_kind IN ('training', 'screening', 'reference', 'incident', 'consent', 'publicity'));

-- The case a consent form or a publicity record belongs to.
CREATE FUNCTION mcm.case_record_case(p_kind text, p_id uuid)
RETURNS uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'consent' THEN (SELECT k.case_id FROM mcm.consent k WHERE k.id = p_id)
               WHEN 'publicity' THEN (SELECT x.case_id FROM mcm.publicity x WHERE x.id = p_id)
           END
$$;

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
               -- Publicity is about the case, not one person.
           END
$$;

CREATE OR REPLACE FUNCTION mcm.team_record_label(p_kind text, p_id uuid)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'publicity' THEN (SELECT pt.name || ', case ' || c.number || ', from ' || to_char(x.started_on, 'YYYY-MM-DD')
                                        FROM mcm.publicity x
                                        JOIN mcm.publicity_type pt ON pt.id = x.type_id
                                        JOIN mcm.case_file c ON c.id = x.case_id WHERE x.id = p_id)
               ELSE
               CASE p_kind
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
           END
$$;

-- Consent forms' and publicity's files are seen by whoever sees the case.
CREATE OR REPLACE FUNCTION mcm.can_see_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN p_kind IN ('consent', 'publicity')
                -- A record that doesn't exist is seen by nobody (a Director sees any case id).
                THEN coalesce((SELECT mcm.can_see_case(p_user, x.case_id)
                                 FROM (SELECT mcm.case_record_case(p_kind, p_id) AS case_id) x
                                WHERE x.case_id IS NOT NULL), false)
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

-- Files are added by whoever may change the case: to a consent form until it is withdrawn, to
-- publicity at any time.
CREATE OR REPLACE FUNCTION mcm.can_edit_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN p_kind = 'consent'
                THEN coalesce((SELECT k.withdrawn_at IS NULL AND mcm.can_edit_case(p_user, k.case_id)
                                 FROM mcm.consent k WHERE k.id = p_id), false)
                WHEN p_kind = 'publicity'
                THEN coalesce((SELECT mcm.can_edit_case(p_user, x.case_id)
                                 FROM (SELECT mcm.case_record_case(p_kind, p_id) AS case_id) x
                                WHERE x.case_id IS NOT NULL), false)
                ELSE coalesce((
                    SELECT mcm.user_has_role(p_user, 'director')
                           AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
                      FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
                     WHERE x.person_id IS NOT NULL), false)
           END
$$;

-- A link to a record-file record must name one that exists.
CREATE OR REPLACE FUNCTION mcm.document_link_check_team()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.team_record_id IS NOT NULL
       AND (CASE WHEN NEW.team_kind IN ('consent', 'publicity') THEN mcm.case_record_case(NEW.team_kind, NEW.team_record_id)
                 ELSE mcm.team_record_person(NEW.team_kind, NEW.team_record_id) END) IS NULL THEN
        RAISE EXCEPTION 'That record doesn''t exist.' USING ERRCODE = 'foreign_key_violation';
    END IF;
    RETURN NEW;
END
$$;
