-- Stage 9a: organizations (REF-3), professionals' organization connections (PRO-1), work
-- contact details (PRO-5) and general notes on professionals (PRO-6). data-model.md
-- "organization", "person_organization", "professional_note".

-- ---------------------------------------------------------------------------------------------
-- Organizations: agencies referred to, police departments, news outlets and so on (REF-3).
-- Maintained by the Administrator; retired, never deleted.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.organization (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL CHECK (btrim(name) <> ''),
    kind        text NOT NULL CHECK (kind IN ('law_enforcement', 'county_cps', 'social_services', 'law_firm',
                                              'legal_aid', 'news_outlet', 'advocacy', 'partner_nonprofit',
                                              'school', 'other')),
    phone       text,
    email       text,
    address     text,
    website     text,
    notes       text,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE UNIQUE INDEX organization_name_idx ON mcm.organization (lower(btrim(name)));
SELECT mcm.enable_standard_triggers('mcm.organization');
REVOKE DELETE ON mcm.organization FROM mcm_app;

-- ---------------------------------------------------------------------------------------------
-- Professional types: an Administrator-maintained list (PRO-1).
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.professional_type (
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
SELECT mcm.enable_standard_triggers('mcm.professional_type');

INSERT INTO mcm.professional_type (name, sort_order)
VALUES ('Officer', 1), ('Detective', 2), ('CPS worker', 3), ('Social worker', 4), ('Attorney', 5),
       ('Journalist', 6), ('Advocate', 7), ('Other', 99);

-- ---------------------------------------------------------------------------------------------
-- A person's organization connections (PRO-1): anyone with one is a professional, current or
-- past. Changed by whoever may edit the person.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.person_organization (
    id                    uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id             uuid NOT NULL REFERENCES mcm.person (id),
    organization_id       uuid NOT NULL REFERENCES mcm.organization (id),
    title                 text,
    professional_type_id  uuid REFERENCES mcm.professional_type (id),
    from_on               date,
    to_on                 date,
    created_at            timestamptz NOT NULL,
    created_by            uuid,
    updated_at            timestamptz NOT NULL,
    updated_by            uuid,
    CHECK (to_on IS NULL OR from_on IS NULL OR to_on >= from_on)
);
CREATE INDEX person_organization_person_idx ON mcm.person_organization (person_id);
CREATE INDEX person_organization_organization_idx ON mcm.person_organization (organization_id);
SELECT mcm.enable_standard_triggers('mcm.person_organization');

-- Work contact details: a contact method tied to one of the person's connections (PRO-5).
ALTER TABLE mcm.contact_method
    ADD COLUMN person_organization_id uuid REFERENCES mcm.person_organization (id);
CREATE INDEX contact_method_person_organization_idx ON mcm.contact_method (person_organization_id)
    WHERE person_organization_id IS NOT NULL;

-- The connection is the same person's.
CREATE FUNCTION mcm.contact_method_check_organization()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.person_organization_id IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM mcm.person_organization o WHERE o.id = NEW.person_organization_id AND o.person_id = NEW.person_id) THEN
        RAISE EXCEPTION 'A work contact detail belongs to one of the same person''s organization connections.'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER contact_method_check_organization
    BEFORE INSERT OR UPDATE OF person_id, person_organization_id ON mcm.contact_method
    FOR EACH ROW EXECUTE FUNCTION mcm.contact_method_check_organization();

-- ---------------------------------------------------------------------------------------------
-- General notes on a professional (PRO-6), shared by everyone who can see the directory. Its
-- author or a Director can edit or remove one; the change log keeps what it said.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.professional_note (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    text        text NOT NULL CHECK (btrim(text) <> ''),
    written_by  uuid NOT NULL REFERENCES mcm.app_user (id),
    written_at  timestamptz NOT NULL DEFAULT now(),
    edited_at   timestamptz,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE INDEX professional_note_person_idx ON mcm.professional_note (person_id);
SELECT mcm.enable_standard_triggers('mcm.professional_note');

-- Whether a person is a professional (has an organization connection, current or past).
CREATE FUNCTION mcm.is_professional(p_person uuid)
RETURNS boolean
LANGUAGE sql
STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (SELECT 1 FROM mcm.person_organization o WHERE o.person_id = p_person)
$$;
