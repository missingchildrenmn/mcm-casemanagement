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

-- PER-6: whether p_user may merge p_person into or with another record: a Director who sees it in
-- full (never their own record), and every case and inquiry it is on, since a merge rewrites them.
CREATE FUNCTION mcm.can_merge_person(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT mcm.user_has_role(p_user, 'director')
       AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = p_person AND p.merged_into IS NULL)
       AND mcm.can_see_person(p_user, p_person)
       AND mcm.can_see_client_data(p_user, p_person)
       AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = p_user AND u.person_id = p_person)
       AND NOT EXISTS (SELECT 1 FROM mcm.case_participant cp WHERE cp.person_id = p_person AND NOT mcm.can_see_case(p_user, cp.case_id))
       AND NOT EXISTS (SELECT 1 FROM mcm.missing_person_profile mp WHERE mp.person_id = p_person AND NOT mcm.can_see_case(p_user, mp.case_id))
       AND NOT EXISTS (SELECT 1 FROM mcm.inquiry i WHERE i.caller_person_id = p_person AND NOT mcm.can_see_inquiry(p_user, i.id))
       AND NOT EXISTS (SELECT 1 FROM mcm.inquiry_help_request h WHERE h.subject_person_id = p_person AND NOT mcm.can_see_inquiry(p_user, h.inquiry_id))
$$;

-- Two free-text values as one: the first, then the second when it adds something.
CREATE FUNCTION mcm.merge_text(p_first text, p_second text)
RETURNS text
LANGUAGE sql IMMUTABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE WHEN nullif(btrim(p_second), '') IS NULL OR btrim(p_second) = btrim(coalesce(p_first, '')) THEN p_first
                WHEN nullif(btrim(p_first), '') IS NULL THEN p_second
                ELSE p_first || E'\n\n' || p_second END
$$;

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
        RAISE EXCEPTION 'Choose two different records.' USING ERRCODE = 'MM001';
    END IF;
    -- Lock both, in a fixed order.
    PERFORM 1 FROM mcm.person WHERE id IN (p_kept, p_merged) ORDER BY id FOR UPDATE;
    SELECT * INTO v_kept FROM mcm.person WHERE id = p_kept;
    SELECT * INTO v_merged FROM mcm.person WHERE id = p_merged;
    IF v_kept.id IS NULL OR v_merged.id IS NULL OR v_kept.merged_into IS NOT NULL OR v_merged.merged_into IS NOT NULL THEN
        RAISE EXCEPTION 'One of the records doesn''t exist or was already merged.' USING ERRCODE = 'MM001';
    END IF;
    IF (SELECT count(*) FROM mcm.app_user WHERE person_id IN (p_kept, p_merged)) > 1 THEN
        RAISE EXCEPTION 'Both records belong to app users: an Administrator must unlink one user first.' USING ERRCODE = 'MM001';
    END IF;
    IF EXISTS (SELECT 1 FROM mcm.missing_person_profile a JOIN mcm.missing_person_profile b ON b.case_id = a.case_id
                WHERE a.person_id = p_kept AND b.person_id = p_merged) THEN
        RAISE EXCEPTION 'Both records have a missing-person profile on the same case: keep one profile first.' USING ERRCODE = 'MM001';
    END IF;
    IF EXISTS (SELECT 1 FROM mcm.case_participant a
                 JOIN mcm.case_participant b ON b.case_id = a.case_id AND b.role = a.role
                 JOIN mcm.background_finding f ON f.case_participant_id = b.id
                WHERE a.person_id = p_kept AND b.person_id = p_merged) THEN
        RAISE EXCEPTION 'Both records have the same part in a case and the merged one has background findings on it.' USING ERRCODE = 'MM001';
    END IF;

    -- Only the pair's own possible connection is recorded with the merge.
    p_candidate := (SELECT m.id FROM mcm.match_candidate m
                     WHERE m.id = p_candidate
                       AND least(m.person_a, m.person_b) = least(p_kept, p_merged)
                       AND greatest(m.person_a, m.person_b) = greatest(p_kept, p_merged));

    -- From here on the merged record is out of the match check: the triggers that the moves below
    -- fire check the kept record, which must not be paired with the record it is absorbing.
    UPDATE mcm.person SET merged_into = p_kept WHERE id = p_merged;

    -- Settle collisions with the kept person's own rows: what the merged row adds is folded into
    -- the kept one first, then the duplicate goes (the change log keeps it).
    UPDATE mcm.person_language k
       SET can_interpret = k.can_interpret OR m.can_interpret,
           is_primary = k.is_primary OR (m.is_primary AND NOT EXISTS (
               SELECT 1 FROM mcm.person_language p WHERE p.person_id = p_kept AND p.is_primary)),
           notes = mcm.merge_text(k.notes, m.notes)
      FROM mcm.person_language m
     WHERE k.person_id = p_kept AND m.person_id = p_merged AND m.language_id = k.language_id;
    DELETE FROM mcm.person_language m USING mcm.person_language k
     WHERE m.person_id = p_merged AND k.person_id = p_kept AND k.language_id = m.language_id;
    IF EXISTS (SELECT 1 FROM mcm.person_language WHERE person_id = p_kept AND is_primary) THEN
        UPDATE mcm.person_language SET is_primary = false WHERE person_id = p_merged AND is_primary;
    END IF;
    UPDATE mcm.person_skill k SET note = mcm.merge_text(k.note, m.note)
      FROM mcm.person_skill m
     WHERE k.person_id = p_kept AND m.person_id = p_merged AND m.skill_id = k.skill_id;
    DELETE FROM mcm.person_skill m USING mcm.person_skill k
     WHERE m.person_id = p_merged AND k.person_id = p_kept AND k.skill_id = m.skill_id;
    UPDATE mcm.case_participant k
       -- Missing dates come from the merged row where they still make a valid range.
       SET from_on = CASE WHEN k.from_on IS NULL AND (k.to_on IS NULL OR m.from_on <= k.to_on) THEN m.from_on ELSE k.from_on END,
           to_on = CASE WHEN k.to_on IS NULL AND (k.from_on IS NULL OR m.to_on >= k.from_on) THEN m.to_on ELSE k.to_on END,
           notes = mcm.merge_text(k.notes, m.notes),
           is_tip_contact = k.is_tip_contact OR m.is_tip_contact,
           age_group = coalesce(k.age_group, m.age_group),
           age_group_reason = CASE WHEN k.age_group IS NULL THEN m.age_group_reason ELSE k.age_group_reason END,
           age_group_set_by = CASE WHEN k.age_group IS NULL THEN m.age_group_set_by ELSE k.age_group_set_by END,
           age_group_set_at = CASE WHEN k.age_group IS NULL THEN m.age_group_set_at ELSE k.age_group_set_at END
      FROM mcm.case_participant m
     WHERE k.person_id = p_kept AND m.person_id = p_merged AND m.case_id = k.case_id AND m.role = k.role;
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
         -- A work contact detail is checked against its organization connection, so the
         -- connections move first.
         ORDER BY c.conrelid = 'mcm.contact_method'::regclass, 1, 2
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
                                         THEN 'From the merged record: ' || btrim(v_merged.notes) END,
                                    -- What the two records disagreed on, so nothing is lost.
                                    CASE WHEN (v_kept.birth_date IS NOT NULL OR v_kept.birth_year IS NOT NULL)
                                              AND (v_merged.birth_date IS NOT NULL OR v_merged.birth_year IS NOT NULL)
                                              AND coalesce(extract(year FROM v_kept.birth_date)::int, v_kept.birth_year)
                                                  IS DISTINCT FROM coalesce(extract(year FROM v_merged.birth_date)::int, v_merged.birth_year)
                                                  OR (v_kept.birth_date IS NOT NULL AND v_merged.birth_date IS NOT NULL
                                                      AND v_kept.birth_date <> v_merged.birth_date)
                                         THEN 'The merged record gave the birth date as '
                                              || coalesce(to_char(v_merged.birth_date, 'YYYY-MM-DD'), 'about ' || v_merged.birth_year) || '.' END,
                                    CASE WHEN v_kept.gender IS NOT NULL AND v_merged.gender IS NOT NULL AND v_kept.gender <> v_merged.gender
                                         THEN 'The merged record gave the gender as ' || v_merged.gender || '.' END), '')
     WHERE id = p_kept;
    -- Records merged into the merged one earlier now point at the kept one.
    UPDATE mcm.person SET merged_into = p_kept WHERE merged_into = p_merged;

    INSERT INTO mcm.person_merge (kept_person_id, merged_person_id, reason, match_candidate_id, merged_by)
    VALUES (p_kept, p_merged, btrim(p_reason), p_candidate, p_user)
    RETURNING id INTO v_id;
    -- The pair is decided (LINK-3), whatever was decided before: they are one record now.
    UPDATE mcm.match_candidate
       SET status = 'same_person', decided_by = p_user, decided_at = now(), note = btrim(p_reason)
     WHERE least(person_a, person_b) = least(p_kept, p_merged) AND greatest(person_a, person_b) = greatest(p_kept, p_merged)
       AND status <> 'same_person';
    -- Its alerts, and those of the merged record's other waiting pairs, are settled: those pairs
    -- drop out of the review (a merged record isn't decided on), and the check below raises them
    -- again against the kept record where they still match.
    UPDATE mcm.alert a SET read_at = now()
     WHERE a.kind = 'possible_match' AND a.read_at IS NULL
       AND a.record_id IN (SELECT m.id FROM mcm.match_candidate m
                            WHERE (least(m.person_a, m.person_b) = least(p_kept, p_merged)
                                   AND greatest(m.person_a, m.person_b) = greatest(p_kept, p_merged))
                               OR (m.status = 'open' AND p_merged IN (m.person_a, m.person_b)));
    -- Pairs the kept person now shares a case or inquiry with drop out (LINK-2), and the kept
    -- person, with everything they now have, is checked again.
    PERFORM mcm.settle_shared_pairs(p_kept);
    PERFORM mcm.check_person_matches(p_kept);
    RETURN v_id;
END
$$;
