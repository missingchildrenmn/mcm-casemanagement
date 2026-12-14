-- Stage 8 (third part): category changes, tags on cases, closure requests and reopening
-- (CASE-7, CASE-13 to CASE-16, CASE-23). data-model.md "Cases".

-- Each change of a case's current category, with its reason (CASE-14). The opening category
-- never changes (CASE-12).
CREATE TABLE mcm.case_category_change (
    id                uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id           uuid NOT NULL REFERENCES mcm.case_file (id),
    from_category_id  uuid NOT NULL REFERENCES mcm.case_category (id),
    to_category_id    uuid NOT NULL REFERENCES mcm.case_category (id),
    reason            text NOT NULL CHECK (btrim(reason) <> ''),
    changed_at        timestamptz NOT NULL DEFAULT now(),
    changed_by        uuid REFERENCES mcm.app_user (id),
    created_at        timestamptz NOT NULL,
    created_by        uuid,
    updated_at        timestamptz NOT NULL,
    updated_by        uuid,
    CHECK (from_category_id <> to_category_id)
);
CREATE INDEX case_category_change_case_idx ON mcm.case_category_change (case_id, changed_at);
SELECT mcm.enable_standard_triggers('mcm.case_category_change');

-- A tag on a case (CASE-15, CASE-16). Removing a tag fills in the removal columns, so the row is
-- the tag's history; adding it again makes a new row.
CREATE TABLE mcm.case_tag (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id     uuid NOT NULL REFERENCES mcm.case_file (id),
    tag_id      uuid NOT NULL REFERENCES mcm.tag (id),
    added_at    timestamptz NOT NULL DEFAULT now(),
    added_by    uuid REFERENCES mcm.app_user (id),
    removed_at  timestamptz,
    removed_by  uuid REFERENCES mcm.app_user (id),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    CHECK (removed_at IS NOT NULL OR removed_by IS NULL)
);
CREATE UNIQUE INDEX case_tag_current_idx ON mcm.case_tag (case_id, tag_id) WHERE removed_at IS NULL;
CREATE INDEX case_tag_tag_idx ON mcm.case_tag (tag_id) WHERE removed_at IS NULL;
SELECT mcm.enable_standard_triggers('mcm.case_tag');

-- A case worker's request to close a case, and a Director's decision (CASE-7, CASE-13). While
-- the approval setting is off, or when a Director closes a case, the request is recorded as
-- approved at once, so every closure has the same record.
CREATE TABLE mcm.case_closure_request (
    id                   uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id              uuid NOT NULL REFERENCES mcm.case_file (id),
    requested_by         uuid REFERENCES mcm.app_user (id),
    requested_at         timestamptz NOT NULL DEFAULT now(),
    reason               text NOT NULL CHECK (btrim(reason) <> ''),
    closing_category_id  uuid NOT NULL REFERENCES mcm.case_category (id),
    -- Tags the requester unticked at the closure review (CASE-23): removed when the case closes.
    remove_tag_ids       uuid[] NOT NULL DEFAULT '{}',
    decision             text CHECK (decision IN ('approved', 'declined')),
    decided_by           uuid REFERENCES mcm.app_user (id),
    decided_at           timestamptz,
    decision_note        text,
    created_at           timestamptz NOT NULL,
    created_by           uuid,
    updated_at           timestamptz NOT NULL,
    updated_by           uuid,
    CHECK ((decision IS NULL) = (decided_at IS NULL))
);
CREATE UNIQUE INDEX case_closure_request_pending_idx ON mcm.case_closure_request (case_id) WHERE decision IS NULL;
SELECT mcm.enable_standard_triggers('mcm.case_closure_request');

-- Closing needs a Director's approval while this is on (CASE-7).
INSERT INTO mcm.setting (name, value) VALUES ('closure_needs_approval', 'true')
    ON CONFLICT (name) DO NOTHING;

-- A Director's alert for a closure request waiting for them, linked to the case.
ALTER TABLE mcm.alert DROP CONSTRAINT alert_kind_check;
ALTER TABLE mcm.alert ADD CONSTRAINT alert_kind_check
    CHECK (kind IN ('access_change', 'access_lockout', 'second_factor_lockout', 'second_factor_reset', 'closure_request'));
