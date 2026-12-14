-- Stage 5 (fourth part): trainings and certifications (TEAM-13, TEAM-14), expiry reminders'
-- period (TEAM-15), position minimums (TEAM-16) and the compliance report (TEAM-24).
-- data-model.md "Affiliations and the team directory".

-- Trainings and certifications, Administrator-maintained (ADM-1), each with a definition and an
-- optional standard validity period (TEAM-13).
CREATE TABLE mcm.training_type (
    id               uuid PRIMARY KEY DEFAULT uuidv7(),
    name             text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition       text,
    kind             text NOT NULL DEFAULT 'training' CHECK (kind IN ('training', 'certification')),
    validity_months  integer CHECK (validity_months IS NULL OR validity_months BETWEEN 1 AND 240),
    sort_order       integer NOT NULL DEFAULT 100,
    retired          boolean NOT NULL DEFAULT false,
    created_at       timestamptz NOT NULL,
    created_by       uuid,
    updated_at       timestamptz NOT NULL,
    updated_by       uuid
);
SELECT mcm.enable_standard_triggers('mcm.training_type');

INSERT INTO mcm.training_type (name, definition, kind, validity_months, sort_order) VALUES
    ('Volunteer orientation', 'MCM''s introduction for every new team member.', 'training', NULL, 1),
    ('Mandated reporter', 'Training on reporting suspected abuse or neglect.', 'certification', 24, 2),
    ('Trauma-informed care', 'Working with families in crisis.', 'training', NULL, 3),
    ('CPR and first aid', 'A current CPR and first aid card.', 'certification', 24, 4);

-- A training or certification a person holds (TEAM-13). Kept by Directors; seen in full by
-- Directors and the person; everyone else sees only the names of current ones (TEAM-14).
CREATE TABLE mcm.person_training (
    id                  uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id           uuid NOT NULL REFERENCES mcm.person (id),
    training_type_id    uuid NOT NULL REFERENCES mcm.training_type (id),
    completed_on        date NOT NULL,
    expires_on          date,
    issuer              text,
    certificate_number  text,
    notes               text,
    created_at          timestamptz NOT NULL,
    created_by          uuid,
    updated_at          timestamptz NOT NULL,
    updated_by          uuid,
    CHECK (expires_on IS NULL OR expires_on >= completed_on)
);
CREATE INDEX person_training_person_idx ON mcm.person_training (person_id);
SELECT mcm.enable_standard_triggers('mcm.person_training');

-- The trainings and certifications a position requires (TEAM-16), kept by Directors. A change
-- applies to everyone in the position at once, and is in the change log like every table.
CREATE TABLE mcm.position_requirement (
    id                   uuid PRIMARY KEY DEFAULT uuidv7(),
    affiliation_type_id  uuid NOT NULL REFERENCES mcm.affiliation_type (id),
    training_type_id     uuid NOT NULL REFERENCES mcm.training_type (id),
    created_at           timestamptz NOT NULL,
    created_by           uuid,
    updated_at           timestamptz NOT NULL,
    updated_by           uuid,
    UNIQUE (affiliation_type_id, training_type_id)
);
SELECT mcm.enable_standard_triggers('mcm.position_requirement');

-- TEAM-15: how many days before expiry a certification counts as "expiring soon" and the
-- reminders go out. Set by the Administrator.
INSERT INTO mcm.setting (name, value) VALUES ('training_reminder_days', '30');

CREATE FUNCTION mcm.training_reminder_days()
RETURNS integer
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((SELECT CASE WHEN s.value ~ '^[0-9]{1,3}$' THEN s.value::integer END
                       FROM mcm.setting s WHERE s.name = 'training_reminder_days'), 30)
$$;

-- Today in Minnesota, for "current", "expiring soon" and "expired".
CREATE FUNCTION mcm.local_today()
RETURNS date
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT (now() AT TIME ZONE 'America/Chicago')::date
$$;

-- A held training's standing: current, expiring (within the reminder period) or expired.
CREATE FUNCTION mcm.training_status(p_expires_on date)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN p_expires_on IS NULL THEN 'current'
               WHEN p_expires_on < mcm.local_today() THEN 'expired'
               WHEN p_expires_on <= mcm.local_today() + mcm.training_reminder_days() THEN 'expiring'
               ELSE 'current'
           END
$$;

-- Who sees a person's training details and certificate copies (TEAM-14): Directors, and the
-- person themselves.
CREATE FUNCTION mcm.can_see_training_details(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.user_has_role(p_user, 'director')
        OR EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = p_user AND u.status = 'active' AND u.person_id = p_person)
$$;
