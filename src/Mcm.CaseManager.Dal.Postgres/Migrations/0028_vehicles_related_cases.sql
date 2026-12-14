-- Stage 9e1: vehicles on a person (LINK-1) and related cases (LINK-4). data-model.md
-- "Connections between cases".

-- A vehicle recorded on a person. It is client data: seen and changed like the person's other
-- names (mcm.can_see_client_data, mcm.can_edit_person). plate_match is the plate with only its
-- letters and digits, upper case, for the cross-case match check (LINK-2).
CREATE TABLE mcm.person_vehicle (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id    uuid NOT NULL REFERENCES mcm.person (id),
    make         text CHECK (char_length(make) <= 100),
    model        text CHECK (char_length(model) <= 100),
    color        text CHECK (char_length(color) <= 100),
    plate        text CHECK (char_length(plate) <= 20),
    plate_state  text CHECK (char_length(plate_state) <= 50),
    notes        text CHECK (char_length(notes) <= 2000),
    plate_match  text GENERATED ALWAYS AS (nullif(upper(regexp_replace(coalesce(plate, ''), '[^A-Za-z0-9]', '', 'g')), '')) STORED,
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CONSTRAINT person_vehicle_described CHECK (coalesce(btrim(make), '') <> '' OR coalesce(btrim(model), '') <> ''
                                               OR coalesce(btrim(plate), '') <> '')
);
CREATE INDEX person_vehicle_person_idx ON mcm.person_vehicle (person_id);
CREATE INDEX person_vehicle_plate_idx ON mcm.person_vehicle (plate_match) WHERE plate_match IS NOT NULL;
SELECT mcm.enable_standard_triggers('mcm.person_vehicle');

-- Two cases a Director has linked as related (LINK-4). Each pair is stored once (case_a < case_b);
-- unlinking keeps the row with who and when, so a pair can be linked again later.
CREATE TABLE mcm.related_case (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    case_a       uuid NOT NULL REFERENCES mcm.case_file (id),
    case_b       uuid NOT NULL REFERENCES mcm.case_file (id),
    reason       text NOT NULL CHECK (btrim(reason) <> '' AND char_length(reason) <= 2000),
    linked_by    uuid NOT NULL REFERENCES mcm.app_user (id),
    linked_at    timestamptz NOT NULL DEFAULT now(),
    unlinked_by  uuid REFERENCES mcm.app_user (id),
    unlinked_at  timestamptz,
    unlink_note  text CHECK (char_length(unlink_note) <= 2000),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CONSTRAINT related_case_ordered CHECK (case_a < case_b),
    CONSTRAINT related_case_unlinked CHECK ((unlinked_at IS NULL) = (unlinked_by IS NULL)),
    CONSTRAINT related_case_unlink_note CHECK (unlinked_at IS NOT NULL OR unlink_note IS NULL)
);
CREATE UNIQUE INDEX related_case_open_idx ON mcm.related_case (case_a, case_b) WHERE unlinked_at IS NULL;
CREATE INDEX related_case_b_idx ON mcm.related_case (case_b);
SELECT mcm.enable_standard_triggers('mcm.related_case');
REVOKE DELETE ON mcm.related_case FROM mcm_app;

-- A link, once made, keeps its cases, reason and who made it; only unlinking changes it.
CREATE FUNCTION mcm.related_case_keep()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.case_a IS DISTINCT FROM OLD.case_a OR NEW.case_b IS DISTINCT FROM OLD.case_b
       OR NEW.reason IS DISTINCT FROM OLD.reason OR NEW.linked_by IS DISTINCT FROM OLD.linked_by
       OR NEW.linked_at IS DISTINCT FROM OLD.linked_at
       OR (OLD.unlinked_at IS NOT NULL AND (NEW.unlinked_at IS DISTINCT FROM OLD.unlinked_at
                                            OR NEW.unlinked_by IS DISTINCT FROM OLD.unlinked_by
                                            OR NEW.unlink_note IS DISTINCT FROM OLD.unlink_note)) THEN
        RAISE EXCEPTION 'A related-case link is kept as it was made; unlink it instead.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER related_case_keep
    BEFORE UPDATE ON mcm.related_case
    FOR EACH ROW EXECUTE FUNCTION mcm.related_case_keep();

-- The alert to the lead and assigned case workers of each case when a link is made (LINK-4).
ALTER TABLE mcm.alert DROP CONSTRAINT alert_kind_check;
ALTER TABLE mcm.alert ADD CONSTRAINT alert_kind_check
    CHECK (kind IN ('access_change', 'access_lockout', 'second_factor_lockout', 'second_factor_reset', 'closure_request', 'new_tip',
                    'related_case'));
