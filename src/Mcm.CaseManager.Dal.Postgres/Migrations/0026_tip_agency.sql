-- Stage 9c (third part): passing a tip to an agency (TIP-3, TIP-11). data-model.md "activity".

-- Activity types the application itself relies on are known by a code; the Administrator may
-- still rename them.
ALTER TABLE mcm.activity_type ADD COLUMN code text UNIQUE;
-- A type the Administrator already added under that name keeps its activities as they are; the
-- application's own then gets a name of its own.
DO $$
DECLARE
    v_name text := 'Passed to agency';
    v_n    integer := 1;
BEGIN
    WHILE EXISTS (SELECT 1 FROM mcm.activity_type WHERE name = v_name) LOOP
        v_n := v_n + 1;
        v_name := 'Passed to agency (' || v_n || ')';
    END LOOP;
    INSERT INTO mcm.activity_type (name, sort_order, definition, code)
    VALUES (v_name, 6,
            'A tip passed to law enforcement or another agency: who it went to, how, and any reference number they gave.',
            'passed_to_agency');
END
$$;

-- The agency, the person spoken to (someone connected to it, PRO-1), how, and the agency's
-- reference number. Only on a "passed to agency" activity, which always names the agency.
ALTER TABLE mcm.activity
    ADD COLUMN agency_organization_id uuid REFERENCES mcm.organization (id),
    ADD COLUMN agency_person_id       uuid REFERENCES mcm.person (id),
    ADD COLUMN agency_method          text CHECK (agency_method IN ('phone', 'email', 'online_form', 'in_person')),
    ADD COLUMN agency_reference       text CHECK (char_length(agency_reference) <= 200);
CREATE INDEX activity_agency_idx ON mcm.activity (agency_organization_id) WHERE agency_organization_id IS NOT NULL;
CREATE INDEX activity_agency_person_idx ON mcm.activity (agency_person_id) WHERE agency_person_id IS NOT NULL;

CREATE FUNCTION mcm.activity_check_agency()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_agency boolean := EXISTS (SELECT 1 FROM mcm.activity_type t WHERE t.id = NEW.type_id AND t.code = 'passed_to_agency');
BEGIN
    IF v_agency AND NEW.agency_organization_id IS NULL THEN
        RAISE EXCEPTION 'A tip passed to an agency names the agency.' USING ERRCODE = 'check_violation';
    END IF;
    IF NOT v_agency AND (NEW.agency_organization_id IS NOT NULL OR NEW.agency_person_id IS NOT NULL
                         OR NEW.agency_method IS NOT NULL OR NEW.agency_reference IS NOT NULL) THEN
        RAISE EXCEPTION 'Only a "passed to agency" activity names an agency.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER activity_check_agency
    BEFORE INSERT OR UPDATE ON mcm.activity
    FOR EACH ROW EXECUTE FUNCTION mcm.activity_check_agency();
