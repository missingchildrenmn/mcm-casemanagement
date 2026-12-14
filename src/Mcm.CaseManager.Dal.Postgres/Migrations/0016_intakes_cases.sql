-- Stage 8 (first part): intakes from help requests and the case record (INQ-6, CASE-1 to CASE-3,
-- CASE-7, CASE-8, CASE-12, CASE-26). data-model.md "Inquiries and intakes" and "Cases".

-- The intake team's assessment of a help request and its decision (CASE-1, CASE-2). MCM's paper
-- intake forms haven't been provided yet, so the assessment is one text field for now; the form's
-- fields are added when the scans arrive. An inquiry can have more than one intake (for example
-- a decline, then an accept when more is known), but only one that opened a case.
CREATE TABLE mcm.intake (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id   uuid NOT NULL REFERENCES mcm.inquiry (id),
    assessed_at  timestamptz NOT NULL DEFAULT now(),
    decision     text NOT NULL CHECK (decision IN ('accept', 'decline', 'refer')),
    reason       text NOT NULL CHECK (btrim(reason) <> ''),
    assessment   text,
    referred_to  text,
    case_id      uuid UNIQUE,
    recorded_by  uuid NOT NULL REFERENCES mcm.app_user (id),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CHECK ((decision = 'accept') = (case_id IS NOT NULL)),
    CHECK (decision <> 'refer' OR btrim(coalesce(referred_to, '')) <> '')
);
CREATE UNIQUE INDEX intake_one_accept_idx ON mcm.intake (inquiry_id) WHERE decision = 'accept';
CREATE INDEX intake_inquiry_idx ON mcm.intake (inquiry_id);
SELECT mcm.enable_standard_triggers('mcm.intake');

-- The rest of the case record (CASE-3, CASE-12, CASE-13). The opening category is set when the
-- case opens and never changes; the current category starts as the opening one; the closing
-- category is set when the case closes. Key dates are dates (MCM's day), not times.
ALTER TABLE mcm.case_file
    ADD COLUMN opening_category_id  uuid REFERENCES mcm.case_category (id),
    ADD COLUMN current_category_id  uuid REFERENCES mcm.case_category (id),
    ADD COLUMN closing_category_id  uuid REFERENCES mcm.case_category (id),
    ADD COLUMN missing_since        date,
    ADD COLUMN reported_on          date,
    ADD COLUMN located_on           date,
    ADD COLUMN closure_reason       text;

-- Cases made before this stage (development and test data only) get the first category.
UPDATE mcm.case_file
   SET opening_category_id = (SELECT id FROM mcm.case_category ORDER BY sort_order, name LIMIT 1),
       current_category_id = (SELECT id FROM mcm.case_category ORDER BY sort_order, name LIMIT 1);
UPDATE mcm.case_file SET closing_category_id = current_category_id WHERE status = 'closed';
ALTER TABLE mcm.case_file
    ALTER COLUMN opening_category_id SET NOT NULL,
    ALTER COLUMN current_category_id SET NOT NULL,
    ADD CONSTRAINT case_file_closing_category_check CHECK ((status = 'closed') = (closing_category_id IS NOT NULL));

ALTER TABLE mcm.intake ADD CONSTRAINT intake_case_fk FOREIGN KEY (case_id) REFERENCES mcm.case_file (id);

-- The opening category never changes (CASE-12).
CREATE FUNCTION mcm.case_keep_opening_category()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.opening_category_id IS DISTINCT FROM OLD.opening_category_id THEN
        RAISE EXCEPTION 'A case''s opening category never changes.' USING ERRCODE = 'check_violation';
    END IF;
    IF NEW.number IS DISTINCT FROM OLD.number THEN
        RAISE EXCEPTION 'A case number never changes.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER case_keep_opening_category BEFORE UPDATE ON mcm.case_file
    FOR EACH ROW EXECUTE FUNCTION mcm.case_keep_opening_category();

-- Every status change with who, when and why (CASE-7). Written when a case opens, closes or
-- reopens.
CREATE TABLE mcm.case_status_history (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id      uuid NOT NULL REFERENCES mcm.case_file (id),
    from_status  text CHECK (from_status IN ('open', 'closed')),
    to_status    text NOT NULL CHECK (to_status IN ('open', 'closed')),
    reason       text,
    changed_at   timestamptz NOT NULL DEFAULT now(),
    changed_by   uuid REFERENCES mcm.app_user (id),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid
);
CREATE INDEX case_status_history_case_idx ON mcm.case_status_history (case_id, changed_at);
SELECT mcm.enable_standard_triggers('mcm.case_status_history');

-- Who assigned whom (CASE-8). Earlier rows have none.
ALTER TABLE mcm.case_assignment ADD COLUMN assigned_by uuid REFERENCES mcm.app_user (id);
