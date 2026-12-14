-- Stage 9e3: merging two person records that turn out to be the same person (PER-6, LINK-3).
-- data-model.md "person_merge".

-- One merge: the record kept, the record merged into it, who, when and why. The merged record
-- stays (merged_into set) so its history and the links it had can still be traced.
CREATE TABLE mcm.person_merge (
    id               uuid PRIMARY KEY DEFAULT uuidv7(),
    kept_person_id   uuid NOT NULL REFERENCES mcm.person (id),
    merged_person_id uuid NOT NULL UNIQUE REFERENCES mcm.person (id),
    reason           text NOT NULL CHECK (btrim(reason) <> '' AND char_length(reason) <= 2000),
    match_candidate_id uuid REFERENCES mcm.match_candidate (id),
    merged_by        uuid NOT NULL REFERENCES mcm.app_user (id),
    merged_at        timestamptz NOT NULL DEFAULT now(),
    created_at       timestamptz NOT NULL,
    created_by       uuid,
    updated_at       timestamptz NOT NULL,
    updated_by       uuid,
    CONSTRAINT person_merge_two CHECK (kept_person_id <> merged_person_id)
);
CREATE INDEX person_merge_kept_idx ON mcm.person_merge (kept_person_id);
SELECT mcm.enable_standard_triggers('mcm.person_merge');
REVOKE UPDATE, DELETE ON mcm.person_merge FROM mcm_app;

-- PER-6: moves everything that names p_merged to p_kept, in one transaction, and marks p_merged
-- as merged into p_kept. Every change goes through the change log like any other. The caller
-- (the data layer) checks that the user is a Director who may see both people.
--
-- Links are moved generically, over every foreign key that points at mcm.person, so a table
-- added later is covered too. Before that, rows that would collide with the kept person's own are
-- settled: a duplicate language, skill, case role or file link of the merged person is removed
-- (the kept person already has it; the change log keeps the removed row). Possible-connection
-- pairs aren't moved: they stay as they were found, and the kept person is checked again after.
CREATE FUNCTION mcm.merge_people(p_kept uuid, p_merged uuid, p_reason text, p_candidate uuid, p_user uuid)
RETURNS uuid
LANGUAGE plpgsql
SET search_path = pg_catalog
SET jit = off
AS $$
DECLARE
    v_kept   mcm.person;
    v_merged mcm.person;
    v_name   text;
    v_id     uuid;
    fk       record;
BEGIN
    IF p_kept = p_merged THEN
        RAISE EXCEPTION 'Choose two different records.' USING ERRCODE = 'check_violation';
    END IF;
    -- Lock both, in a fixed order.
    PERFORM 1 FROM mcm.person WHERE id IN (p_kept, p_merged) ORDER BY id FOR UPDATE;
    SELECT * INTO v_kept FROM mcm.person WHERE id = p_kept;
    SELECT * INTO v_merged FROM mcm.person WHERE id = p_merged;
    IF v_kept.id IS NULL OR v_merged.id IS NULL OR v_kept.merged_into IS NOT NULL OR v_merged.merged_into IS NOT NULL THEN
        RAISE EXCEPTION 'One of the records doesn''t exist or was already merged.' USING ERRCODE = 'no_data_found';
    END IF;
    IF (SELECT count(*) FROM mcm.app_user WHERE person_id IN (p_kept, p_merged)) > 1 THEN
        RAISE EXCEPTION 'Both records belong to app users: an Administrator must unlink one user first.' USING ERRCODE = 'check_violation';
    END IF;
    IF EXISTS (SELECT 1 FROM mcm.missing_person_profile a JOIN mcm.missing_person_profile b ON b.case_id = a.case_id
                WHERE a.person_id = p_kept AND b.person_id = p_merged) THEN
        RAISE EXCEPTION 'Both records have a missing-person profile on the same case: keep one profile first.' USING ERRCODE = 'check_violation';
    END IF;
    IF EXISTS (SELECT 1 FROM mcm.case_participant a
                 JOIN mcm.case_participant b ON b.case_id = a.case_id AND b.role = a.role
                 JOIN mcm.background_finding f ON f.case_participant_id = b.id
                WHERE a.person_id = p_kept AND b.person_id = p_merged) THEN
        RAISE EXCEPTION 'Both records have the same part in a case and the merged one has background findings on it.' USING ERRCODE = 'check_violation';
    END IF;

    -- Only the pair's own possible connection is recorded with the merge.
    p_candidate := (SELECT m.id FROM mcm.match_candidate m
                     WHERE m.id = p_candidate
                       AND least(m.person_a, m.person_b) = least(p_kept, p_merged)
                       AND greatest(m.person_a, m.person_b) = greatest(p_kept, p_merged));

    -- Settle collisions with the kept person's own rows.
    DELETE FROM mcm.person_language m USING mcm.person_language k
     WHERE m.person_id = p_merged AND k.person_id = p_kept AND k.language_id = m.language_id;
    IF EXISTS (SELECT 1 FROM mcm.person_language WHERE person_id = p_kept AND is_primary) THEN
        UPDATE mcm.person_language SET is_primary = false WHERE person_id = p_merged AND is_primary;
    END IF;
    DELETE FROM mcm.person_skill m USING mcm.person_skill k
     WHERE m.person_id = p_merged AND k.person_id = p_kept AND k.skill_id = m.skill_id;
    DELETE FROM mcm.case_participant m USING mcm.case_participant k
     WHERE m.person_id = p_merged AND k.person_id = p_kept AND k.case_id = m.case_id AND k.role = m.role;
    DELETE FROM mcm.document_link m USING mcm.document_link k
     WHERE m.person_id = p_merged AND k.person_id = p_kept AND k.document_id = m.document_id;

    -- Move every link.
    FOR fk IN
        SELECT c.conrelid::regclass AS tbl, a.attname AS col
          FROM pg_constraint c
          JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey)
         WHERE c.contype = 'f' AND c.confrelid = 'mcm.person'::regclass
           AND NOT (c.conrelid = 'mcm.person'::regclass AND a.attname = 'merged_into')
           AND c.conrelid NOT IN ('mcm.match_candidate'::regclass, 'mcm.person_merge'::regclass)
         ORDER BY 1, 2
    LOOP
        EXECUTE format('UPDATE %s SET %I = $1 WHERE %I = $2', fk.tbl, fk.col, fk.col) USING p_kept, p_merged;
    END LOOP;

    -- The merged record's name stays findable as another name of the kept person.
    v_name := concat_ws(' ', nullif(v_merged.given_name, ''), nullif(v_merged.family_name, ''));
    IF mcm.search_text(v_name) <> mcm.search_text(concat_ws(' ', nullif(v_kept.given_name, ''), nullif(v_kept.family_name, '')))
       AND NOT EXISTS (SELECT 1 FROM mcm.person_alias WHERE person_id = p_kept AND mcm.search_text(name) = mcm.search_text(v_name)) THEN
        INSERT INTO mcm.person_alias (person_id, name, kind) VALUES (p_kept, v_name, 'other');
    END IF;
    -- What the kept record lacks comes from the merged one; differences are kept in the notes.
    UPDATE mcm.person
       -- A full date of birth from the merged record replaces a bare year that agrees with it.
       SET birth_date = CASE WHEN v_kept.birth_date IS NULL
                              AND (v_kept.birth_year IS NULL OR v_kept.birth_year = extract(year FROM v_merged.birth_date))
                             THEN v_merged.birth_date ELSE v_kept.birth_date END,
           birth_year = CASE WHEN v_kept.birth_date IS NULL AND v_merged.birth_date IS NOT NULL
                              AND (v_kept.birth_year IS NULL OR v_kept.birth_year = extract(year FROM v_merged.birth_date))
                             THEN NULL
                             WHEN v_kept.birth_date IS NULL AND v_kept.birth_year IS NULL
                             THEN v_merged.birth_year
                             ELSE v_kept.birth_year END,
           gender = coalesce(v_kept.gender, v_merged.gender),
           interpreter_needed = v_kept.interpreter_needed OR v_merged.interpreter_needed,
           notes = nullif(concat_ws(E'\n\n', nullif(btrim(v_kept.notes), ''),
                                    CASE WHEN nullif(btrim(v_merged.notes), '') IS NOT NULL
                                         THEN 'From the merged record: ' || btrim(v_merged.notes) END), '')
     WHERE id = p_kept;
    UPDATE mcm.person SET merged_into = p_kept WHERE id = p_merged;
    -- Records merged into the merged one earlier now point at the kept one.
    UPDATE mcm.person SET merged_into = p_kept WHERE merged_into = p_merged;

    INSERT INTO mcm.person_merge (kept_person_id, merged_person_id, reason, match_candidate_id, merged_by)
    VALUES (p_kept, p_merged, btrim(p_reason), p_candidate, p_user)
    RETURNING id INTO v_id;
    -- The pair is decided, if it came from the review (LINK-3).
    UPDATE mcm.match_candidate
       SET status = 'same_person', decided_by = p_user, decided_at = now(), note = coalesce(note, btrim(p_reason))
     WHERE least(person_a, person_b) = least(p_kept, p_merged) AND greatest(person_a, person_b) = greatest(p_kept, p_merged)
       AND status = 'open';
    -- Their alerts are settled.
    UPDATE mcm.alert a SET read_at = now()
     WHERE a.kind = 'possible_match' AND a.read_at IS NULL
       AND a.record_id IN (SELECT m.id FROM mcm.match_candidate m
                            WHERE least(m.person_a, m.person_b) = least(p_kept, p_merged)
                              AND greatest(m.person_a, m.person_b) = greatest(p_kept, p_merged));
    -- The kept person, with everything they now have, is checked again (LINK-2).
    PERFORM mcm.check_person_matches(p_kept);
    RETURN v_id;
END
$$;
