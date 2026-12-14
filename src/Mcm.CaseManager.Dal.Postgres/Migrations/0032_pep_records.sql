-- Stage 9f2: outside records on a PEP's file (PEP-3, PEP-4), with their visibility (PEP-14) and
-- files. data-model.md "Previously encountered persons (PEPs)".

-- PEP-3: something outside MCM's caseload. PEP-4: an allegation or a charge always has its legal
-- status, and every record says what it was matched on and how sure the match is. Kept with the
-- person (not one designation), so it stays through a closed and renewed designation.
CREATE TABLE mcm.pep_record (
    id               uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id        uuid NOT NULL REFERENCES mcm.person (id),
    kind             text NOT NULL CHECK (kind IN ('missing_incident', 'allegation', 'charge', 'conviction', 'protection_order', 'other')),
    record_date      date,
    jurisdiction     text CHECK (char_length(jurisdiction) <= 200),
    record_number    text CHECK (char_length(record_number) <= 200),
    description      text NOT NULL CHECK (btrim(description) <> '' AND char_length(description) <= 4000),
    legal_status     text CHECK (legal_status IN ('alleged', 'charged', 'convicted', 'dismissed', 'unknown')),
    matched_on       text[] NOT NULL CHECK (cardinality(matched_on) > 0
                                            AND matched_on <@ ARRAY['name', 'date_of_birth', 'address', 'photo', 'other']),
    match_confidence text NOT NULL CHECK (match_confidence IN ('confirmed', 'likely', 'possible')),
    source           text NOT NULL CHECK (source IN ('public_record', 'law_enforcement', 'news_report', 'family_report', 'other')),
    -- PEP-14: shared with the file's readers (the default), or for the Directors only.
    visibility       text NOT NULL DEFAULT 'shared' CHECK (visibility IN ('shared', 'directors')),
    recorded_by      uuid NOT NULL REFERENCES mcm.app_user (id),
    recorded_at      timestamptz NOT NULL DEFAULT now(),
    created_at       timestamptz NOT NULL,
    created_by       uuid,
    updated_at       timestamptz NOT NULL,
    updated_by       uuid,
    -- PEP-4: an allegation or a charge always says where it stands; nothing else has a legal status.
    CONSTRAINT pep_record_status CHECK ((kind IN ('allegation', 'charge')) = (legal_status IS NOT NULL))
);
CREATE INDEX pep_record_person_idx ON mcm.pep_record (person_id);
SELECT mcm.enable_standard_triggers('mcm.pep_record');
-- Corrected, not removed (as background findings).
REVOKE DELETE ON mcm.pep_record FROM mcm_app;

-- PEP-3: the people involved: a person record, or a name for someone not in MCM's records.
CREATE TABLE mcm.pep_record_person (
    id             uuid PRIMARY KEY DEFAULT uuidv7(),
    pep_record_id  uuid NOT NULL REFERENCES mcm.pep_record (id),
    person_id      uuid REFERENCES mcm.person (id),
    name           text CHECK (btrim(name) <> '' AND char_length(name) <= 200),
    role           text CHECK (char_length(role) <= 200),
    created_at     timestamptz NOT NULL,
    created_by     uuid,
    updated_at     timestamptz NOT NULL,
    updated_by     uuid,
    CONSTRAINT pep_record_person_who CHECK ((person_id IS NULL) <> (name IS NULL)),
    -- Each person once on a record; checked at commit, so a merge (PER-6) can settle a person
    -- who ends up on a record twice (mcm.pep_record_person_settle).
    CONSTRAINT pep_record_person_once UNIQUE (pep_record_id, person_id) DEFERRABLE INITIALLY DEFERRED
);
CREATE INDEX pep_record_person_record_idx ON mcm.pep_record_person (pep_record_id);
CREATE INDEX pep_record_person_person_idx ON mcm.pep_record_person (person_id);
-- Each name once on a record.
CREATE UNIQUE INDEX pep_record_person_name_once_idx ON mcm.pep_record_person (pep_record_id, lower(btrim(name))) WHERE name IS NOT NULL;

-- PER-6: a merge moves people involved to the kept record. One who is then on a record twice,
-- or is the record's own PEP, is settled: the extra row goes (the change log keeps it).
CREATE FUNCTION mcm.pep_record_person_settle()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM mcm.pep_record r WHERE r.id = NEW.pep_record_id AND r.person_id = NEW.person_id)
       OR EXISTS (SELECT 1 FROM mcm.pep_record_person x
                   WHERE x.pep_record_id = NEW.pep_record_id AND x.person_id = NEW.person_id AND x.id <> NEW.id) THEN
        DELETE FROM mcm.pep_record_person WHERE id = NEW.id;
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER pep_record_person_settle
    AFTER UPDATE OF person_id ON mcm.pep_record_person
    FOR EACH ROW EXECUTE FUNCTION mcm.pep_record_person_settle();

-- ...and a record moved to a person already named on it no longer names them as someone else.
CREATE FUNCTION mcm.pep_record_settle()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    DELETE FROM mcm.pep_record_person x WHERE x.pep_record_id = NEW.id AND x.person_id = NEW.person_id;
    RETURN NULL;
END
$$;
CREATE TRIGGER pep_record_settle
    AFTER UPDATE OF person_id ON mcm.pep_record
    FOR EACH ROW WHEN (NEW.person_id IS DISTINCT FROM OLD.person_id)
    EXECUTE FUNCTION mcm.pep_record_settle();
SELECT mcm.enable_standard_triggers('mcm.pep_record_person');

-- PEP-6, PEP-14: shared records are read by whoever reads the file; Directors-only ones by the
-- Directors. Directors (who may see the file, never their own) record and correct them.
CREATE FUNCTION mcm.can_see_pep_record(p_user uuid, p_record uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT coalesce((SELECT mcm.can_see_pep_file(p_user, r.person_id)
                            AND (r.visibility = 'shared' OR mcm.user_has_role(p_user, 'director'))
                       FROM mcm.pep_record r WHERE r.id = p_record), false)
$$;

CREATE FUNCTION mcm.can_edit_pep_record(p_user uuid, p_record uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT coalesce((SELECT mcm.user_has_role(p_user, 'director') AND mcm.can_see_pep_file(p_user, r.person_id)
                       FROM mcm.pep_record r WHERE r.id = p_record), false)
$$;

-- ---------------------------------------------------------------------------------------------
-- PEP-3: documents attached to an outside record, seen with it.
-- ---------------------------------------------------------------------------------------------
ALTER TABLE mcm.document_link DROP CONSTRAINT document_link_team_kind;
ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_team_kind CHECK (team_kind IN ('training', 'screening', 'reference', 'incident', 'consent', 'publicity', 'finding', 'pep_record'));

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
               WHEN 'pep_record' THEN (SELECT r.person_id FROM mcm.pep_record r WHERE r.id = p_id)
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
                   -- PEP-4: an unconfirmed match says so wherever the label appears.
                   WHEN 'pep_record' THEN (SELECT 'Outside record' || CASE WHEN r.match_confidence = 'confirmed' THEN '' ELSE ' (possible match)' END
                                                  || coalesce(', ' || to_char(r.record_date, 'YYYY-MM-DD'), '')
                                             FROM mcm.pep_record r WHERE r.id = p_id)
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
                WHEN p_kind = 'pep_record' THEN mcm.can_see_pep_record(p_user, p_id)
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
                WHEN p_kind = 'pep_record' THEN mcm.can_edit_pep_record(p_user, p_id)
                ELSE coalesce((
                    SELECT mcm.user_has_role(p_user, 'director')
                           AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
                      FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
                     WHERE x.person_id IS NOT NULL), false)
           END
$$;
