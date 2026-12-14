-- Stage 9f3b: the Directors' consolidated file of a PEP (PEP-11) and highlights on it (PEP-13).
-- data-model.md "Previously encountered persons (PEPs)".

-- PEP-11: the consolidated file itself is a query (PepConsolidatedDal): the person's part in each
-- case, background findings on it, inquiries and tips where they were the caller or subject,
-- activities where they were the interpreter or agency contact, and documents linked to them or
-- their findings. A merge (PER-6) moves every link to the kept record, so merged records' items are
-- found too.

-- PEP-13: an item a Director marks as a highlight, so it stands out; with a comment. Material
-- drawn from cases, so for the Directors only (PEP-14). Unmarking removes the row (the change log
-- keeps it).
CREATE TABLE mcm.pep_highlight (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    item_kind   text NOT NULL CHECK (item_kind IN ('case_participant', 'background_finding', 'inquiry', 'activity', 'document')),
    item_id     uuid NOT NULL,
    -- Written up to 1000 characters; room for merges to join several without cutting any.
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

-- PER-6: an item marked on both records is kept once, with both comments.
CREATE FUNCTION mcm.pep_highlight_settle()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_kept uuid;
BEGIN
    SELECT h.id INTO v_kept FROM mcm.pep_highlight h
     WHERE h.person_id = NEW.person_id AND h.item_kind = NEW.item_kind AND h.item_id = NEW.item_id AND h.id <> NEW.id;
    IF v_kept IS NOT NULL THEN
        UPDATE mcm.pep_highlight h
           SET comment = concat_ws(E'\n', nullif(h.comment, ''), nullif(NEW.comment, ''))
         WHERE h.id = v_kept;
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
