-- Stage 9f3a: the Directors' own material on a PEP's file: notes and documents that aren't tied
-- to any case (PEP-12), and the summary at the top of the file (PEP-13), each Directors only or
-- shared with the file's readers (PEP-14). data-model.md "Previously encountered persons (PEPs)".

-- PEP-12: a note, with any documents attached to it. Kept with the person, so it stays through a
-- closed and renewed designation. Notes default to Directors only (PEP-14).
CREATE TABLE mcm.pep_note (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    title       text NOT NULL CHECK (btrim(title) <> '' AND char_length(title) <= 200),
    body        text CHECK (char_length(body) <= 8000),
    visibility  text NOT NULL DEFAULT 'directors' CHECK (visibility IN ('shared', 'directors')),
    written_by  uuid NOT NULL REFERENCES mcm.app_user (id),
    written_at  timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE INDEX pep_note_person_idx ON mcm.pep_note (person_id);
SELECT mcm.enable_standard_triggers('mcm.pep_note');
-- Corrected, not removed: every edit is in the change log.
REVOKE DELETE ON mcm.pep_note FROM mcm_app;

-- PEP-13: the summary at the top of the file, one per person. Every edit is in the change log.
CREATE TABLE mcm.pep_summary (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    summary     text NOT NULL CHECK (char_length(summary) <= 10000),
    visibility  text NOT NULL DEFAULT 'directors' CHECK (visibility IN ('shared', 'directors')),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    -- Checked at commit, so a merge (PER-6) can settle two summaries (mcm.pep_summary_settle).
    CONSTRAINT pep_summary_once UNIQUE (person_id) DEFERRABLE INITIALLY DEFERRED
);

-- PER-6: a merge moves the merged record's summary to the kept one. When the kept record has its
-- own, the two are joined into it, and Directors only if either was. Too long to join, the merge is
-- refused (MM001, as the merge's own refusals) rather than cutting either short.
CREATE FUNCTION mcm.pep_summary_settle()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_kept uuid;
    v_joined text;
BEGIN
    SELECT s.id, concat_ws(E'\n\n', nullif(s.summary, ''), nullif(NEW.summary, ''))
      INTO v_kept, v_joined
      FROM mcm.pep_summary s WHERE s.person_id = NEW.person_id AND s.id <> NEW.id;
    IF v_kept IS NOT NULL THEN
        IF char_length(v_joined) > 10000 THEN
            RAISE EXCEPTION 'The two PEP file summaries together are too long to keep: shorten one, then merge.'
                USING ERRCODE = 'MM001';
        END IF;
        UPDATE mcm.pep_summary s
           SET summary = v_joined,
               visibility = CASE WHEN 'directors' IN (s.visibility, NEW.visibility) THEN 'directors' ELSE 'shared' END
         WHERE s.id = v_kept;
        DELETE FROM mcm.pep_summary WHERE id = NEW.id;
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER pep_summary_settle
    AFTER UPDATE OF person_id ON mcm.pep_summary
    FOR EACH ROW WHEN (NEW.person_id IS DISTINCT FROM OLD.person_id)
    EXECUTE FUNCTION mcm.pep_summary_settle();
SELECT mcm.enable_standard_triggers('mcm.pep_summary');

-- PEP-6, PEP-14: shared material is read by whoever reads the file; Directors-only material by
-- the Directors. Directors (who may see the file, never their own) write and correct it.
CREATE FUNCTION mcm.can_see_pep_material(p_user uuid, p_person uuid, p_visibility text)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT mcm.can_see_pep_file(p_user, p_person) AND (p_visibility = 'shared' OR mcm.user_has_role(p_user, 'director'))
$$;

CREATE FUNCTION mcm.can_see_pep_note(p_user uuid, p_note uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT coalesce((SELECT mcm.can_see_pep_material(p_user, n.person_id, n.visibility)
                       FROM mcm.pep_note n WHERE n.id = p_note), false)
$$;

CREATE FUNCTION mcm.can_edit_pep_note(p_user uuid, p_note uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT coalesce((SELECT mcm.user_has_role(p_user, 'director') AND mcm.can_see_pep_file(p_user, n.person_id)
                       FROM mcm.pep_note n WHERE n.id = p_note), false)
$$;

-- ---------------------------------------------------------------------------------------------
-- PEP-12: documents on the file that aren't tied to a case, attached to a note and seen with it.
-- ---------------------------------------------------------------------------------------------
ALTER TABLE mcm.document_link DROP CONSTRAINT document_link_team_kind;
ALTER TABLE mcm.document_link
    ADD CONSTRAINT document_link_team_kind CHECK (team_kind IN ('training', 'screening', 'reference', 'incident', 'consent', 'publicity', 'finding', 'pep_record', 'pep_note'));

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
               WHEN 'pep_note' THEN (SELECT n.person_id FROM mcm.pep_note n WHERE n.id = p_id)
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
                   WHEN 'pep_note' THEN (SELECT 'PEP file note: ' || n.title FROM mcm.pep_note n WHERE n.id = p_id)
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
                WHEN p_kind = 'pep_note' THEN mcm.can_see_pep_note(p_user, p_id)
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
                WHEN p_kind = 'pep_note' THEN mcm.can_edit_pep_note(p_user, p_id)
                ELSE coalesce((
                    SELECT mcm.user_has_role(p_user, 'director')
                           AND x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
                      FROM (SELECT mcm.team_record_person(p_kind, p_id) AS person_id) x
                     WHERE x.person_id IS NOT NULL), false)
           END
$$;
