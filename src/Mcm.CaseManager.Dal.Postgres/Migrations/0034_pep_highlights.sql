-- Stage 9f3b: the Directors' consolidated file of a PEP (PEP-11) and highlights on it (PEP-13).
-- data-model.md "Previously encountered persons (PEPs)".

-- PEP-11: the consolidated file itself is a query (PepConsolidatedDal): the person's part in each
-- case, background findings on it, inquiries and tips where they were the caller or subject,
-- activities where they were the interpreter or agency contact, and documents linked to them or
-- their findings. A merge (PER-6) moves every link to the kept record, so merged records' items are
-- found too.

-- Whether p_user may see an item of the consolidated file: a highlight on one they can't see (a
-- case they take part in, TEAM-11; a protected tip's source, TIP-2) is hidden from them with it.
-- An item that no longer exists hides nothing more than its highlight's comment: shown.
CREATE FUNCTION mcm.can_see_pep_item(p_user uuid, p_kind text, p_id uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT coalesce(CASE p_kind
               WHEN 'case_participant' THEN (SELECT mcm.can_see_case(p_user, cp.case_id) FROM mcm.case_participant cp WHERE cp.id = p_id)
               WHEN 'background_finding' THEN (SELECT mcm.can_see_case(p_user, f.case_id) FROM mcm.background_finding f WHERE f.id = p_id)
               WHEN 'inquiry' THEN (SELECT mcm.can_see_inquiry(p_user, i.id)
                                           AND (NOT EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = i.id AND tp.source_protected)
                                                OR mcm.can_see_tip_source(p_user, i.id))
                                      FROM mcm.inquiry i WHERE i.id = p_id)
               WHEN 'activity' THEN (SELECT mcm.can_see_activity(p_user, a.id) FROM mcm.activity a WHERE a.id = p_id)
               WHEN 'document' THEN (SELECT mcm.can_see_document(p_user, d.id) FROM mcm.document d WHERE d.id = p_id)
           END, true)
$$;

-- PEP-13: an item a Director marks as a highlight, so it stands out; with a comment. Material
-- drawn from cases, so for the Directors only (PEP-14). Unmarking removes the row (the change log
-- keeps it).
CREATE TABLE mcm.pep_highlight (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    item_kind   text NOT NULL CHECK (item_kind IN ('case_participant', 'background_finding', 'inquiry', 'activity', 'document')),
    item_id     uuid NOT NULL,
    comment     text CHECK (char_length(comment) <= 10000),
    marked_by   uuid NOT NULL REFERENCES mcm.app_user (id),
    marked_at   timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    -- Each item once; checked at commit, so a merge (PER-6) can settle an item marked on both records.
    CONSTRAINT pep_highlight_once UNIQUE (person_id, item_kind, item_id) DEFERRABLE INITIALLY DEFERRED
);

-- PER-6: an item marked on both records is kept once, with both comments (a repeated one once).
-- Too long to join, the merge is refused (MM001, as the merge's own refusals).
CREATE FUNCTION mcm.pep_highlight_settle()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_kept   uuid;
    v_joined text;
BEGIN
    SELECT h.id, mcm.merge_text(h.comment, NEW.comment) INTO v_kept, v_joined FROM mcm.pep_highlight h
     WHERE h.person_id = NEW.person_id AND h.item_kind = NEW.item_kind AND h.item_id = NEW.item_id AND h.id <> NEW.id;
    IF v_kept IS NOT NULL THEN
        IF char_length(v_joined) > 10000 THEN
            RAISE EXCEPTION 'The highlight comments on the two records are too long to keep together: shorten one, then merge.'
                USING ERRCODE = 'MM001';
        END IF;
        UPDATE mcm.pep_highlight h SET comment = v_joined WHERE h.id = v_kept;
        DELETE FROM mcm.pep_highlight WHERE id = NEW.id;
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER pep_highlight_settle
    AFTER UPDATE OF person_id ON mcm.pep_highlight
    FOR EACH ROW WHEN (NEW.person_id IS DISTINCT FROM OLD.person_id)
    EXECUTE FUNCTION mcm.pep_highlight_settle();
SELECT mcm.enable_standard_triggers('mcm.pep_highlight');

-- PER-6: a merge folds the merged record's part in a case into the kept record's same part, and
-- removes it. A highlight on the removed part moves to the kept part, so it isn't lost.
CREATE FUNCTION mcm.case_participant_highlight_follow()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_kept uuid;
BEGIN
    SELECT k.id INTO v_kept
      FROM mcm.person p
      JOIN mcm.case_participant k ON k.person_id = p.merged_into AND k.case_id = OLD.case_id AND k.role = OLD.role
     WHERE p.id = OLD.person_id;
    IF v_kept IS NOT NULL THEN
        UPDATE mcm.pep_highlight SET item_id = v_kept WHERE item_kind = 'case_participant' AND item_id = OLD.id;
    END IF;
    RETURN OLD;
END
$$;
CREATE TRIGGER case_participant_highlight_follow
    BEFORE DELETE ON mcm.case_participant
    FOR EACH ROW EXECUTE FUNCTION mcm.case_participant_highlight_follow();
