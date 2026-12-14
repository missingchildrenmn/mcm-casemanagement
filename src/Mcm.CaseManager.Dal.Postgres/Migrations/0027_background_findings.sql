-- Stage 9d: background findings on a case participant (BGC-1 to BGC-6). data-model.md
-- "background_finding".

-- A finding belongs to one person's participation in one case. case_id is the participation's
-- case, kept here so every access check and report filters on the case directly.
CREATE TABLE mcm.background_finding (
    id                   uuid PRIMARY KEY DEFAULT uuidv7(),
    case_participant_id  uuid NOT NULL REFERENCES mcm.case_participant (id),
    case_id              uuid NOT NULL REFERENCES mcm.case_file (id),
    source               text NOT NULL CHECK (btrim(source) <> '' AND char_length(source) <= 200),
    record_type          text NOT NULL CHECK (record_type IN ('criminal_case', 'arrest', 'warrant', 'protection_order', 'registry_entry', 'other')),
    jurisdiction         text CHECK (char_length(jurisdiction) <= 200),
    record_number        text CHECK (char_length(record_number) <= 200),
    record_date          date,
    description          text CHECK (char_length(description) <= 4000),
    disposition          text CHECK (char_length(disposition) <= 1000),
    -- BGC-2: what it was matched on, and how sure the match is.
    matched_on           text[] NOT NULL CHECK (cardinality(matched_on) > 0
                                                AND matched_on <@ ARRAY['name', 'date_of_birth', 'address', 'photo', 'other']),
    match_confidence     text NOT NULL CHECK (match_confidence IN ('confirmed', 'likely', 'possible')),
    checked_by           uuid NOT NULL REFERENCES mcm.app_user (id),
    checked_on           date NOT NULL,
    notes                text CHECK (char_length(notes) <= 4000),
    created_at           timestamptz NOT NULL,
    created_by           uuid,
    updated_at           timestamptz NOT NULL,
    updated_by           uuid
);
CREATE INDEX background_finding_participant_idx ON mcm.background_finding (case_participant_id);
CREATE INDEX background_finding_case_idx ON mcm.background_finding (case_id);
SELECT mcm.enable_standard_triggers('mcm.background_finding');
-- Findings are corrected, not removed (a same-name record that isn't this person is marked
-- as such in its confidence and notes); they go with their case under the retention policy (BGC-6).
REVOKE DELETE ON mcm.background_finding FROM mcm_app;

-- The case is always the participation's, and a finding never moves to another participation.
CREATE FUNCTION mcm.background_finding_check_case()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND NEW.case_participant_id IS DISTINCT FROM OLD.case_participant_id THEN
        RAISE EXCEPTION 'A finding stays with its participation.' USING ERRCODE = 'check_violation';
    END IF;
    NEW.case_id := (SELECT cp.case_id FROM mcm.case_participant cp WHERE cp.id = NEW.case_participant_id);
    RETURN NEW;
END
$$;
CREATE TRIGGER background_finding_check_case
    BEFORE INSERT OR UPDATE ON mcm.background_finding
    FOR EACH ROW EXECUTE FUNCTION mcm.background_finding_check_case();

-- BGC-3: seen with the case, by whoever sees the case; changed by whoever may change it.
CREATE FUNCTION mcm.can_see_finding(p_user uuid, p_finding uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((SELECT mcm.can_see_case(p_user, f.case_id) FROM mcm.background_finding f WHERE f.id = p_finding), false)
$$;

CREATE FUNCTION mcm.can_edit_finding(p_user uuid, p_finding uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((SELECT mcm.can_edit_case(p_user, f.case_id) FROM mcm.background_finding f WHERE f.id = p_finding), false)
$$;

-- ---------------------------------------------------------------------------------------------
-- BGC-4: copies of the records found, as files that hang only on the finding and are seen with
-- the case (like a consent form's or publicity's).
-- ---------------------------------------------------------------------------------------------
ALTER TABLE mcm.document_link DROP CONSTRAINT document_link_team_kind;
ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_team_kind CHECK (team_kind IN ('training', 'screening', 'reference', 'incident', 'consent', 'publicity', 'finding'));

CREATE OR REPLACE FUNCTION mcm.case_record_case(p_kind text, p_id uuid)
RETURNS uuid
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'consent' THEN (SELECT k.case_id FROM mcm.consent k WHERE k.id = p_id)
               WHEN 'publicity' THEN (SELECT x.case_id FROM mcm.publicity x WHERE x.id = p_id)
               WHEN 'finding' THEN (SELECT f.case_id FROM mcm.background_finding f WHERE f.id = p_id)
           END
$$;

-- A finding's label never names the person: it is shown only where its case is seen. An
-- unconfirmed one says it is a possible match wherever the label appears (BGC-2).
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
               WHEN 'finding' THEN (SELECT 'Background finding' || CASE WHEN f.match_confidence = 'confirmed' THEN '' ELSE ' (possible match)' END
                                         || ', case ' || c.number || ', checked ' || to_char(f.checked_on, 'YYYY-MM-DD')
                                      FROM mcm.background_finding f
                                      JOIN mcm.case_file c ON c.id = f.case_id WHERE f.id = p_id)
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

CREATE OR REPLACE FUNCTION mcm.can_see_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN p_kind IN ('consent', 'publicity', 'finding')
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

CREATE OR REPLACE FUNCTION mcm.can_edit_team_record(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN p_kind = 'consent'
                THEN coalesce((SELECT k.withdrawn_at IS NULL AND mcm.can_edit_case(p_user, k.case_id)
                                 FROM mcm.consent k WHERE k.id = p_id), false)
                WHEN p_kind IN ('publicity', 'finding')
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

CREATE OR REPLACE FUNCTION mcm.document_link_check_team()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.team_record_id IS NOT NULL
       AND (CASE WHEN NEW.team_kind IN ('consent', 'publicity', 'finding') THEN mcm.case_record_case(NEW.team_kind, NEW.team_record_id)
                 ELSE mcm.team_record_person(NEW.team_kind, NEW.team_record_id) END) IS NULL THEN
        RAISE EXCEPTION 'That record doesn''t exist.' USING ERRCODE = 'foreign_key_violation';
    END IF;
    RETURN NEW;
END
$$;
