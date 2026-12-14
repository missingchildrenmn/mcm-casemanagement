-- Stage 10b: volunteer hours (VOL-1 to VOL-5). data-model.md "Affiliations and the team directory".

-- VOL-1: the kinds of time, a list the Administrator maintains (ADM-1).
CREATE TABLE mcm.time_type (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition  text,
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.time_type');
INSERT INTO mcm.time_type (name, sort_order) VALUES
    ('Case work', 1), ('Intake and phones', 2), ('Training', 3), ('Events and outreach', 4), ('Administration', 5), ('Board', 6);

-- VOL-1, VOL-3: hours a person gave, on a day or over a period. VOL-4: one entry at most for an
-- activity's duration, so nothing is entered twice.
CREATE TABLE mcm.time_entry (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id     uuid NOT NULL REFERENCES mcm.person (id),
    worked_on     date NOT NULL,
    period_end    date CHECK (period_end > worked_on),
    hours         numeric(6, 2) NOT NULL CHECK (hours > 0 AND hours <= 1000),
    time_type_id  uuid NOT NULL REFERENCES mcm.time_type (id),
    case_id       uuid REFERENCES mcm.case_file (id),
    activity_id   uuid UNIQUE REFERENCES mcm.activity (id),
    note          text CHECK (char_length(note) <= 1000),
    entered_by    uuid NOT NULL REFERENCES mcm.app_user (id),
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid,
    -- A day's hours fit in the day; a period's in the period.
    CONSTRAINT time_entry_fits CHECK (hours <= 24 * (coalesce(period_end, worked_on) - worked_on + 1))
);
CREATE INDEX time_entry_person_idx ON mcm.time_entry (person_id, worked_on);
CREATE INDEX time_entry_worked_idx ON mcm.time_entry (worked_on);
SELECT mcm.enable_standard_triggers('mcm.time_entry');

-- VOL-5: people see and change their own entries; Directors see and correct everyone's, and
-- enter hours for team members who don't use the system.
CREATE FUNCTION mcm.can_see_time(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.user_has_role(p_user, 'director')
        OR EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = p_user AND u.person_id = p_person)
$$;

-- VOL-1: a case on an entry is one of the person's own: one they are assigned to (or were).
CREATE FUNCTION mcm.time_entry_case_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    -- A merge (PER-6) moves the entries as they are.
    IF TG_OP = 'UPDATE' AND NEW.person_id IS DISTINCT FROM OLD.person_id AND mcm.is_merge_move(OLD.person_id, NEW.person_id) THEN
        RETURN NEW;
    END IF;
    -- Checked when set: an entry stays correctable after the person's account link changes.
    IF NEW.case_id IS NOT NULL AND (TG_OP = 'INSERT' OR NEW.case_id IS DISTINCT FROM OLD.case_id) AND NOT EXISTS (
           SELECT 1 FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
            WHERE a.case_id = NEW.case_id AND u.person_id = NEW.person_id) THEN
        RAISE EXCEPTION 'An entry can name only one of the person''s own cases.' USING ERRCODE = 'check_violation';
    END IF;
    IF NEW.activity_id IS NOT NULL AND (TG_OP = 'INSERT' OR NEW.activity_id IS DISTINCT FROM OLD.activity_id) AND NOT EXISTS (
           SELECT 1 FROM mcm.activity a JOIN mcm.app_user u ON u.id = a.recorded_by
            WHERE a.id = NEW.activity_id AND u.person_id = NEW.person_id) THEN
        RAISE EXCEPTION 'Hours from an activity go to the person who recorded it.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER time_entry_case_check
    BEFORE INSERT OR UPDATE OF case_id, activity_id, person_id ON mcm.time_entry
    FOR EACH ROW EXECUTE FUNCTION mcm.time_entry_case_check();
