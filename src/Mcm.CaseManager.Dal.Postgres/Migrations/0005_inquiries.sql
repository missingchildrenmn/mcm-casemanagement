-- Inquiries and activities (requirements INQ-1 to INQ-5, INQ-7 to INQ-10, TIP-1, ACT-1, ACT-3;
-- data-model.md "Inquiries and intakes" and "Work on inquiries and cases").

-- Inquiry types (INQ-2). Administrator-maintained (stage 5 adds the screen); values in use are
-- retired, never deleted. `code` ties a type to its detail tab; types added later have no code
-- and so no tab of their own.
CREATE TABLE mcm.inquiry_type (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    code        text UNIQUE CHECK (code IN ('unclassified', 'help_request', 'tip', 'question', 'other')),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.inquiry_type');

INSERT INTO mcm.inquiry_type (code, name, sort_order) VALUES
    ('unclassified', 'Not yet classified', 1),
    ('help_request', 'Help request', 2),
    ('tip', 'Tip / information report', 3),
    ('question', 'General question', 4),
    ('other', 'Other', 5);

-- Every incoming contact (INQ-1). Only received_at is required. The caller's name and phone stay
-- as given, even when a person record is linked.
CREATE TABLE mcm.inquiry (
    id                    uuid PRIMARY KEY DEFAULT uuidv7(),
    number                text NOT NULL UNIQUE,
    received_at           timestamptz NOT NULL,
    channel               text CHECK (channel IN ('phone', 'email', 'web', 'in_person', 'other')),
    type_id               uuid NOT NULL REFERENCES mcm.inquiry_type (id),
    first_type_id         uuid NOT NULL REFERENCES mcm.inquiry_type (id),
    recorded_at           timestamptz NOT NULL DEFAULT now(),
    recorded_by           uuid REFERENCES mcm.app_user (id),
    caller_name           text,
    caller_phone          text,
    caller_person_id      uuid REFERENCES mcm.person (id),
    about_name            text,
    about_age             text,
    police_agency         text,
    police_case_number    text,
    description           text,
    description_source    text CHECK (description_source IN ('caller', 'documented', 'law_enforcement', 'mcm_verified')),
    status                text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'closed')),
    closed_at             timestamptz,
    related_inquiry_id    uuid REFERENCES mcm.inquiry (id),
    back_entered          boolean NOT NULL DEFAULT false,
    created_at            timestamptz NOT NULL,
    created_by            uuid,
    updated_at            timestamptz NOT NULL,
    updated_by            uuid,
    CHECK ((status = 'closed') = (closed_at IS NOT NULL)),
    CHECK (related_inquiry_id IS NULL OR related_inquiry_id <> id)
);
CREATE INDEX inquiry_received_idx ON mcm.inquiry (received_at);
CREATE INDEX inquiry_caller_person_idx ON mcm.inquiry (caller_person_id);
CREATE INDEX inquiry_related_idx ON mcm.inquiry (related_inquiry_id);
SELECT mcm.enable_standard_triggers('mcm.inquiry');

-- Every open/close/reopen, with the reason (INQ-8, data-model.md "Conventions").
CREATE TABLE mcm.inquiry_status_history (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id   uuid NOT NULL REFERENCES mcm.inquiry (id),
    from_status  text,
    to_status    text NOT NULL,
    reason       text,
    changed_at   timestamptz NOT NULL DEFAULT now(),
    changed_by   uuid REFERENCES mcm.app_user (id),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid
);
CREATE INDEX inquiry_status_history_idx ON mcm.inquiry_status_history (inquiry_id, changed_at);
SELECT mcm.enable_standard_triggers('mcm.inquiry_status_history');

-- Help request details tab (INQ-4, INQ-5). One row per inquiry at most; it survives a change of
-- type, so nothing entered is lost (INQ-2).
CREATE TABLE mcm.inquiry_help_request (
    id                    uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id            uuid NOT NULL UNIQUE REFERENCES mcm.inquiry (id),
    subject_person_id     uuid REFERENCES mcm.person (id),
    last_contact          text,
    last_contact_source   text CHECK (last_contact_source IN ('caller', 'documented', 'law_enforcement', 'mcm_verified')),
    evidence_status       text,
    priority              text CHECK (priority IN ('urgent', 'high', 'normal', 'low')),
    assigned_user_id      uuid REFERENCES mcm.app_user (id),
    disposition           text CHECK (disposition IN ('information_given', 'referred', 'intake_started',
                              'insufficient_information', 'duplicate', 'out_of_scope', 'other')),
    created_at            timestamptz NOT NULL,
    created_by            uuid,
    updated_at            timestamptz NOT NULL,
    updated_by            uuid
);
SELECT mcm.enable_standard_triggers('mcm.inquiry_help_request');

-- Tip details tab (TIP-1). source_protected is stored now; the protection that differs from
-- ordinary tip visibility depends on attaching tips to cases, which comes with tip_case in stage 9.
CREATE TABLE mcm.inquiry_tip (
    id                       uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id               uuid NOT NULL UNIQUE REFERENCES mcm.inquiry (id),
    information_at           timestamptz,
    information_approximate  boolean NOT NULL DEFAULT false,
    information_when_text    text,
    information_where        text,
    source_protected         boolean NOT NULL DEFAULT false,
    verification             text NOT NULL DEFAULT 'unverified' CHECK (verification IN (
                                 'unverified', 'corroborated', 'verified', 'discounted', 'could_not_verify')),
    follow_up_user_id        uuid REFERENCES mcm.app_user (id),
    created_at               timestamptz NOT NULL,
    created_by               uuid,
    updated_at               timestamptz NOT NULL,
    updated_by               uuid
);
SELECT mcm.enable_standard_triggers('mcm.inquiry_tip');

-- How long the whole intake team sees a new tip (TIP-12), in hours.
INSERT INTO mcm.setting (name, value) VALUES ('tip_intake_window_hours', '48');

CREATE FUNCTION mcm.tip_window_hours()
RETURNS integer
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((SELECT value::integer FROM mcm.setting WHERE name = 'tip_intake_window_hours'), 48)
$$;

-- Who may see an inquiry (INQ-7, TIP-12). Every inquiry query filters with this.
--  - not a tip: the intake team, case workers and Directors;
--  - a tip: Directors always; the intake team (which includes case workers) for the intake
--    window after it was recorded; after that, case workers. (From stage 9, a tip attached to a
--    case becomes case content, and MCM's own people are protected from stage 5: both narrow
--    this function, nowhere else.)
CREATE FUNCTION mcm.can_see_inquiry(p_user uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1
          FROM mcm.inquiry i
          JOIN mcm.inquiry_type t ON t.id = i.type_id
         WHERE i.id = p_inquiry
           AND CASE
                   WHEN t.code IS DISTINCT FROM 'tip' THEN mcm.user_has_role(p_user, 'intake')
                   ELSE mcm.user_has_role(p_user, 'director')
                        OR (mcm.user_has_role(p_user, 'intake')
                            AND now() < i.recorded_at + make_interval(hours => mcm.tip_window_hours()))
                        OR mcm.user_has_role(p_user, 'case_worker')
               END)
$$;


CREATE FUNCTION mcm.can_edit_inquiry(p_user uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_inquiry(p_user, p_inquiry)
$$;

-- Activity types (ACT-1): Administrator-maintained.
CREATE TABLE mcm.activity_type (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.activity_type');

INSERT INTO mcm.activity_type (name, sort_order) VALUES
    ('Phone call', 1),
    ('Meeting', 2),
    ('Email or message', 3),
    ('Research', 4),
    ('Law enforcement contact', 5),
    ('Service provided', 6),
    ('Other', 99);

-- Something that happened on an inquiry or a case (ACT-1). Activities are never deleted:
-- corrections are edits, and the change log keeps the earlier text (ACT-3). The application
-- login has no DELETE right on this table.
CREATE TABLE mcm.activity (
    id                  uuid PRIMARY KEY DEFAULT uuidv7(),
    inquiry_id          uuid REFERENCES mcm.inquiry (id),
    case_id             uuid REFERENCES mcm.case_file (id),
    type_id             uuid NOT NULL REFERENCES mcm.activity_type (id),
    occurred_at         timestamptz NOT NULL,
    duration_minutes    integer CHECK (duration_minutes BETWEEN 0 AND 10080),
    participants        text,
    narrative           text,
    next_steps          text,
    information_source  text CHECK (information_source IN ('caller', 'documented', 'law_enforcement', 'mcm_verified')),
    recorded_by         uuid REFERENCES mcm.app_user (id),
    created_at          timestamptz NOT NULL,
    created_by          uuid,
    updated_at          timestamptz NOT NULL,
    updated_by          uuid,
    CHECK ((inquiry_id IS NULL) <> (case_id IS NULL))
);
CREATE INDEX activity_inquiry_idx ON mcm.activity (inquiry_id, occurred_at);
CREATE INDEX activity_case_idx ON mcm.activity (case_id, occurred_at);
SELECT mcm.enable_standard_triggers('mcm.activity');
REVOKE DELETE ON mcm.activity FROM mcm_app;

-- An activity is visible with the record it belongs to.
CREATE FUNCTION mcm.can_see_activity(p_user uuid, p_activity uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.activity a
         WHERE a.id = p_activity
           AND CASE WHEN a.inquiry_id IS NOT NULL THEN mcm.can_see_inquiry(p_user, a.inquiry_id)
                    ELSE mcm.can_see_case(p_user, a.case_id) END)
$$;

CREATE FUNCTION mcm.can_edit_activity(p_user uuid, p_activity uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.activity a
         WHERE a.id = p_activity
           AND CASE WHEN a.inquiry_id IS NOT NULL THEN mcm.can_edit_inquiry(p_user, a.inquiry_id)
                    ELSE mcm.can_edit_case(p_user, a.case_id) END)
$$;
