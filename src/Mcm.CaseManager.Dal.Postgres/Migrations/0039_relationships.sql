-- Stage 11a: standing relationships between people (PER-7), used by the conflict-of-interest
-- warning (TEAM-7). data-model.md "person_relationship".

-- A relationship between two people, independent of any case. Parent and guardian read from A to B
-- (A is the parent of B); the others read both ways. Each is recorded once: a symmetric pair
-- doesn't care which person is A.
CREATE TABLE mcm.person_relationship (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_a_id uuid NOT NULL REFERENCES mcm.person (id),
    person_b_id uuid NOT NULL REFERENCES mcm.person (id),
    kind        text NOT NULL CHECK (kind IN ('parent', 'guardian', 'sibling', 'partner', 'relative', 'friend', 'other')),
    notes       text CHECK (char_length(notes) <= 2000),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    CHECK (person_a_id <> person_b_id)
);
CREATE UNIQUE INDEX person_relationship_pair
    ON mcm.person_relationship (
        (CASE WHEN kind IN ('parent', 'guardian') THEN person_a_id ELSE least(person_a_id, person_b_id) END),
        (CASE WHEN kind IN ('parent', 'guardian') THEN person_b_id ELSE greatest(person_a_id, person_b_id) END),
        kind);
CREATE INDEX person_relationship_a ON mcm.person_relationship (person_a_id);
CREATE INDEX person_relationship_b ON mcm.person_relationship (person_b_id);
SELECT mcm.enable_standard_triggers('mcm.person_relationship');

-- How the relationship reads from one side: from A ("parent of") or from B ("child of").
CREATE FUNCTION mcm.relationship_label(p_kind text, p_from_a boolean)
RETURNS text
LANGUAGE sql IMMUTABLE PARALLEL SAFE
SET search_path = pg_catalog
AS $$
    SELECT CASE p_kind
               WHEN 'parent' THEN CASE WHEN p_from_a THEN 'parent of' ELSE 'child of' END
               WHEN 'guardian' THEN CASE WHEN p_from_a THEN 'guardian of' ELSE 'under the guardianship of' END
               WHEN 'sibling' THEN 'sibling of'
               WHEN 'partner' THEN 'partner of'
               WHEN 'relative' THEN 'relative of'
               WHEN 'friend' THEN 'friend of'
               ELSE 'other relationship with'
           END
$$;

-- PER-6: a merge rewrites the record's relationships too, so the Director must see the client data
-- of everyone it is related to (never their own record, TEAM-11). As 0030, plus the last line.
CREATE OR REPLACE FUNCTION mcm.can_merge_person(p_user uuid, p_person uuid)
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
       AND NOT EXISTS (SELECT 1 FROM mcm.person_relationship r
                        WHERE p_person IN (r.person_a_id, r.person_b_id)
                          AND NOT mcm.can_see_client_data(p_user, CASE WHEN r.person_a_id = p_person THEN r.person_b_id ELSE r.person_a_id END))
$$;

-- PER-6: as a merge begins (the merged record is marked, before its links move), the pair's own
-- relationships go, and a relationship the merged record shares with the kept one is folded into
-- the kept one's row (notes kept, up to the 2000-character limit), so the move can't make a duplicate or a self-relationship.
-- The change log keeps what was removed.
CREATE FUNCTION mcm.person_merge_relationships()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_kept   uuid := NEW.merged_into;
    v_merged uuid := NEW.id;
BEGIN
    DELETE FROM mcm.person_relationship
     WHERE (person_a_id = v_kept AND person_b_id = v_merged) OR (person_a_id = v_merged AND person_b_id = v_kept);
    -- One statement: the kept rows take the merged rows' notes, then the merged rows go.
    WITH pairs AS (
        SELECT m.id AS merged_row, k.id AS kept_row, m.notes
          FROM (SELECT r.id, r.kind, r.notes,
                       CASE WHEN r.person_a_id = v_merged THEN v_kept ELSE r.person_a_id END AS a,
                       CASE WHEN r.person_b_id = v_merged THEN v_kept ELSE r.person_b_id END AS b
                  FROM mcm.person_relationship r
                 WHERE v_merged IN (r.person_a_id, r.person_b_id)) m
          JOIN mcm.person_relationship k
            ON k.kind = m.kind AND v_kept IN (k.person_a_id, k.person_b_id)
           AND CASE WHEN m.kind IN ('parent', 'guardian')
                    THEN k.person_a_id = m.a AND k.person_b_id = m.b
                    ELSE least(k.person_a_id, k.person_b_id) = least(m.a, m.b)
                     AND greatest(k.person_a_id, k.person_b_id) = greatest(m.a, m.b) END
    ), folded AS (
        UPDATE mcm.person_relationship k SET notes = left(mcm.merge_text(k.notes, p.notes), 2000)
          FROM pairs p
         WHERE k.id = p.kept_row AND mcm.merge_text(k.notes, p.notes) IS DISTINCT FROM k.notes
        RETURNING k.id
    )
    DELETE FROM mcm.person_relationship r USING pairs p WHERE r.id = p.merged_row;
    RETURN NULL;
END
$$;
CREATE TRIGGER person_merge_relationships
    AFTER UPDATE OF merged_into ON mcm.person
    FOR EACH ROW
    WHEN (OLD.merged_into IS NULL AND NEW.merged_into IS NOT NULL)
    EXECUTE FUNCTION mcm.person_merge_relationships();
