-- MCM's intake form (CASE-1, INQ-13). An intake is a type of inquiry: the call that starts it is
-- an inquiry, and its form is filled in during that call or later ones. Everything on the form is
-- optional, and goes on the case when the intake is accepted. data-model.md "Inquiries and intakes".

-- The type that says an inquiry is an intake. A type MCM already added under the name becomes it.
ALTER TABLE mcm.inquiry_type DROP CONSTRAINT inquiry_type_code_check;
ALTER TABLE mcm.inquiry_type ADD CONSTRAINT inquiry_type_code_check
    CHECK (code IN ('unclassified', 'help_request', 'intake', 'tip', 'question', 'other'));
INSERT INTO mcm.inquiry_type (code, name, sort_order) VALUES ('intake', 'Intake', 2)
    ON CONFLICT (name) DO UPDATE SET code = 'intake', retired = false;

-- The description, history and last-seen part of the form, which the missing-person profile
-- (CASE-5) shares: the profile gets the columns it doesn't have yet. "photo_available",
-- "glasses", "contact_lenses", "braces" and "retainer" are yes, no or unknown; empty is not asked.
ALTER TABLE mcm.missing_person_profile
    ADD COLUMN sex                  text CHECK (char_length(sex) <= 200),
    ADD COLUMN gender_identity      text CHECK (char_length(gender_identity) <= 200),
    ADD COLUMN complexion           text CHECK (char_length(complexion) <= 200),
    ADD COLUMN race_ethnicity       text CHECK (char_length(race_ethnicity) <= 200),
    ADD COLUMN tribal_affiliation   text CHECK (char_length(tribal_affiliation) <= 200),
    ADD COLUMN dental               text CHECK (char_length(dental) <= 4000),
    ADD COLUMN glasses              text CHECK (glasses IN ('yes', 'no', 'unknown')),
    ADD COLUMN contact_lenses       text CHECK (contact_lenses IN ('yes', 'no', 'unknown')),
    ADD COLUMN braces               text CHECK (braces IN ('yes', 'no', 'unknown')),
    ADD COLUMN retainer             text CHECK (retainer IN ('yes', 'no', 'unknown')),
    ADD COLUMN photo_available      text CHECK (photo_available IN ('yes', 'no', 'unknown')),
    ADD COLUMN tattoos_piercings    text CHECK (char_length(tattoos_piercings) <= 4000),
    ADD COLUMN scars_birthmarks     text CHECK (char_length(scars_birthmarks) <= 4000),
    ADD COLUMN clothing             text CHECK (char_length(clothing) <= 4000),
    ADD COLUMN last_seen_text       text CHECK (char_length(last_seen_text) <= 200),
    ADD COLUMN with_someone         text CHECK (char_length(with_someone) <= 4000),
    ADD COLUMN likely_with_now      text CHECK (char_length(likely_with_now) <= 4000),
    ADD COLUMN high_risk_activity   text CHECK (char_length(high_risk_activity) <= 4000),
    ADD COLUMN missing_before       text CHECK (char_length(missing_before) <= 4000),
    ADD COLUMN abuse_history        text CHECK (char_length(abuse_history) <= 4000),
    ADD COLUMN drugs_alcohol        text CHECK (char_length(drugs_alcohol) <= 4000),
    ADD COLUMN school               text CHECK (char_length(school) <= 4000),
    ADD COLUMN associates           text CHECK (char_length(associates) <= 4000),
    ADD COLUMN associates_criminal  text CHECK (char_length(associates_criminal) <= 4000),
    -- Made when an intake was accepted and not saved by anyone since: what the form left blank is
    -- still offered from the person's profile on an earlier case.
    ADD COLUMN from_intake          boolean NOT NULL DEFAULT false;

-- The intake form of an inquiry: one at most, kept whatever the type becomes (INQ-2). The age as
-- given, the police agency and the police case number stay on the inquiry itself. What it says is
-- as reported by the caller; it names nobody's person record until the intake is accepted.
CREATE TABLE mcm.inquiry_intake_form (
    id                        uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id                uuid NOT NULL UNIQUE REFERENCES mcm.inquiry (id) ON DELETE CASCADE,
    given_name                text CHECK (char_length(given_name) <= 100),
    middle_name               text CHECK (char_length(middle_name) <= 100),
    family_name               text CHECK (char_length(family_name) <= 100),
    birth_date                date,
    missing_on                date,
    -- Shared with mcm.missing_person_profile.
    height                    text CHECK (char_length(height) <= 200),
    weight                    text CHECK (char_length(weight) <= 200),
    build                     text CHECK (char_length(build) <= 200),
    hair                      text CHECK (char_length(hair) <= 200),
    eyes                      text CHECK (char_length(eyes) <= 200),
    distinguishing_features   text CHECK (char_length(distinguishing_features) <= 4000),
    risk_notes                text CHECK (char_length(risk_notes) <= 4000),
    last_seen_at              timestamptz,
    last_seen_location        text CHECK (char_length(last_seen_location) <= 4000),
    circumstances             text CHECK (char_length(circumstances) <= 20000),
    sex                       text CHECK (char_length(sex) <= 200),
    gender_identity           text CHECK (char_length(gender_identity) <= 200),
    complexion                text CHECK (char_length(complexion) <= 200),
    race_ethnicity            text CHECK (char_length(race_ethnicity) <= 200),
    tribal_affiliation        text CHECK (char_length(tribal_affiliation) <= 200),
    dental                    text CHECK (char_length(dental) <= 4000),
    glasses                   text CHECK (glasses IN ('yes', 'no', 'unknown')),
    contact_lenses            text CHECK (contact_lenses IN ('yes', 'no', 'unknown')),
    braces                    text CHECK (braces IN ('yes', 'no', 'unknown')),
    retainer                  text CHECK (retainer IN ('yes', 'no', 'unknown')),
    photo_available           text CHECK (photo_available IN ('yes', 'no', 'unknown')),
    tattoos_piercings         text CHECK (char_length(tattoos_piercings) <= 4000),
    scars_birthmarks          text CHECK (char_length(scars_birthmarks) <= 4000),
    clothing                  text CHECK (char_length(clothing) <= 4000),
    last_seen_text            text CHECK (char_length(last_seen_text) <= 200),
    with_someone              text CHECK (char_length(with_someone) <= 4000),
    likely_with_now           text CHECK (char_length(likely_with_now) <= 4000),
    high_risk_activity        text CHECK (char_length(high_risk_activity) <= 4000),
    missing_before            text CHECK (char_length(missing_before) <= 4000),
    abuse_history             text CHECK (char_length(abuse_history) <= 4000),
    drugs_alcohol             text CHECK (char_length(drugs_alcohol) <= 4000),
    school                    text CHECK (char_length(school) <= 4000),
    associates                text CHECK (char_length(associates) <= 4000),
    associates_criminal       text CHECK (char_length(associates_criminal) <= 4000),
    -- Reporting law enforcement.
    additional_jurisdictions  text CHECK (char_length(additional_jurisdictions) <= 1000),
    officer_name              text CHECK (char_length(officer_name) <= 200),
    officer_phone             text CHECK (char_length(officer_phone) <= 100),
    agency_address            text CHECK (char_length(agency_address) <= 500),
    ncic_number               text CHECK (char_length(ncic_number) <= 100),
    ncmec_number              text CHECK (char_length(ncmec_number) <= 100),
    -- Vehicle.
    vehicle_year              text CHECK (char_length(vehicle_year) <= 20),
    vehicle_make              text CHECK (char_length(vehicle_make) <= 100),
    vehicle_model             text CHECK (char_length(vehicle_model) <= 100),
    vehicle_color             text CHECK (char_length(vehicle_color) <= 100),
    vehicle_plate             text CHECK (char_length(vehicle_plate) <= 20),
    vehicle_plate_state       text CHECK (char_length(vehicle_plate_state) <= 50),
    -- The person requesting assistance.
    requester_given_name      text CHECK (char_length(requester_given_name) <= 100),
    requester_family_name     text CHECK (char_length(requester_family_name) <= 100),
    requester_address         text CHECK (char_length(requester_address) <= 500),
    requester_phone           text CHECK (char_length(requester_phone) <= 100),
    requester_email           text CHECK (char_length(requester_email) <= 200),
    requester_relation        text CHECK (char_length(requester_relation) <= 200),
    created_at                timestamptz NOT NULL,
    created_by                uuid,
    updated_at                timestamptz NOT NULL,
    updated_by                uuid
);
SELECT mcm.enable_standard_triggers('mcm.inquiry_intake_form');

-- The form's additional permitted contacts.
CREATE TABLE mcm.inquiry_intake_contact (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id   uuid NOT NULL REFERENCES mcm.inquiry (id) ON DELETE CASCADE,
    given_name   text CHECK (char_length(given_name) <= 100),
    family_name  text CHECK (char_length(family_name) <= 100),
    address      text CHECK (char_length(address) <= 500),
    phone        text CHECK (char_length(phone) <= 100),
    email        text CHECK (char_length(email) <= 200),
    relation     text CHECK (char_length(relation) <= 200),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CONSTRAINT inquiry_intake_contact_named CHECK (coalesce(btrim(given_name), '') <> '' OR coalesce(btrim(family_name), '') <> '')
);
CREATE INDEX inquiry_intake_contact_inquiry_idx ON mcm.inquiry_intake_contact (inquiry_id);
SELECT mcm.enable_standard_triggers('mcm.inquiry_intake_contact');

-- Someone the family lets MCM talk to about the case (CASE-4), from the form.
ALTER TABLE mcm.case_participant DROP CONSTRAINT case_participant_role_check;
ALTER TABLE mcm.case_participant ADD CONSTRAINT case_participant_role_check
    CHECK (role IN ('subject', 'reporting_party', 'parent_guardian', 'relative', 'friend', 'permitted_contact',
                    'law_enforcement', 'other'));

-- The police may be on it before the family has a case number (CASE-6): a law-enforcement
-- reference may name only the agency.
ALTER TABLE mcm.external_reference ALTER COLUMN reference_number DROP NOT NULL;
ALTER TABLE mcm.external_reference ADD CONSTRAINT external_reference_number_or_agency
    CHECK (reference_number IS NOT NULL OR (kind = 'law_enforcement' AND coalesce(btrim(agency), '') <> ''));

-- LINK-1: the form asks for the year; free text, since callers say "2014 or 2015".
ALTER TABLE mcm.person_vehicle ADD COLUMN year text CHECK (char_length(year) <= 20);
