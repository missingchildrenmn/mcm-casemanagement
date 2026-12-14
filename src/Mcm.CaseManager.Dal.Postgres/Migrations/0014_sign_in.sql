-- Stage 7 (first part): sign-in with Microsoft, Google and Apple accounts (ADM-2), access codes
-- (ADM-6), requests for access and their approval (ADM-5, ADM-7), more than one account per user
-- (ADM-9), access-change alerts (ADM-10) and the sign-in history events (AUD-10).
-- data-model.md "Users, access and audit".

-- A sign-in account of a user (ADM-2, ADM-9). Sign-in looks up provider + subject only, never
-- an email address. "development" is the stand-in provider of the development sign-in page; it
-- works only on development and test databases.
CREATE TABLE mcm.user_login (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    user_id     uuid NOT NULL REFERENCES mcm.app_user (id),
    provider    text NOT NULL CHECK (provider IN ('microsoft', 'google', 'apple', 'development')),
    subject     text NOT NULL CHECK (btrim(subject) <> ''),
    tenant_id   text,
    email       text,
    name        text,
    last_used   timestamptz,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    UNIQUE (provider, subject)
);
CREATE INDEX user_login_user_idx ON mcm.user_login (user_id);
SELECT mcm.enable_standard_triggers('mcm.user_login');

-- An access code the Administrator made for a named person (ADM-6). Only a hash of the code is
-- kept; the code is shown once, when it is made. A first-administrator code is made from the
-- command line on a new deployment (deploy/runbooks): while no active Administrator exists, the
-- request it makes is approved at once as an Administrator; otherwise it is an ordinary code.
CREATE TABLE mcm.access_code (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    code_hash    bytea NOT NULL UNIQUE,
    made_for     text NOT NULL CHECK (btrim(made_for) <> ''),
    first_administrator  boolean NOT NULL DEFAULT false,
    expires_at   timestamptz NOT NULL,
    used_at      timestamptz,
    revoked_at   timestamptz,
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CHECK (used_at IS NULL OR revoked_at IS NULL)
);
SELECT mcm.enable_standard_triggers('mcm.access_code', 'code_hash');

-- A request for access (ADM-5) and how it was decided (ADM-7, ADM-9).
CREATE TABLE mcm.access_request (
    id              uuid PRIMARY KEY DEFAULT uuidv7(),
    provider        text NOT NULL CHECK (provider IN ('microsoft', 'google', 'apple', 'development')),
    subject         text NOT NULL,
    tenant_id       text,
    reported_email  text,
    reported_name   text,
    name_entered    text NOT NULL CHECK (btrim(name_entered) <> ''),
    access_code_id  uuid NOT NULL UNIQUE REFERENCES mcm.access_code (id),
    requested_at    timestamptz NOT NULL DEFAULT now(),
    status          text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'approved', 'declined')),
    decided_by      uuid REFERENCES mcm.app_user (id),
    decided_at      timestamptz,
    user_id         uuid REFERENCES mcm.app_user (id),
    created_at      timestamptz NOT NULL,
    created_by      uuid,
    updated_at      timestamptz NOT NULL,
    updated_by      uuid,
    CHECK ((status = 'pending') = (decided_at IS NULL)),
    CHECK ((status = 'approved') = (user_id IS NOT NULL))
);
-- One open request per account.
CREATE UNIQUE INDEX access_request_pending_idx ON mcm.access_request (provider, subject) WHERE status = 'pending';
CREATE INDEX access_request_account_idx ON mcm.access_request (provider, subject, requested_at);
SELECT mcm.enable_standard_triggers('mcm.access_request');

-- Wrong access codes, counted per account for the lockout: 5 in an hour locks the account out of
-- making requests for an hour (ADM-6). Also written to the access log.
CREATE TABLE mcm.access_code_failure (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    provider    text NOT NULL,
    subject     text NOT NULL,
    at          timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE INDEX access_code_failure_account_idx ON mcm.access_code_failure (provider, subject, at);
SELECT mcm.enable_standard_triggers('mcm.access_code_failure');

-- An alert for one user (data-model.md "alert"). Content-free: a kind and a linked record, never
-- names or case facts in the alert itself. Stage 7 raises access-change alerts for Directors
-- (ADM-10) and access-code lockout alerts for Administrators (ADM-6); later stages add kinds and
-- the content-free emails (TASK-3).
CREATE TABLE mcm.alert (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    user_id      uuid NOT NULL REFERENCES mcm.app_user (id),
    kind         text NOT NULL CHECK (kind IN ('access_change', 'access_lockout')),
    record_type  text,
    record_id    uuid,
    raised_at    timestamptz NOT NULL DEFAULT now(),
    read_at      timestamptz,
    emailed_at   timestamptz,
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid
);
CREATE INDEX alert_user_idx ON mcm.alert (user_id, read_at, raised_at);
SELECT mcm.enable_standard_triggers('mcm.alert');

-- Raises one alert for every active user holding the role (stored role, not expanded: a
-- Director alert goes to Directors only).
CREATE FUNCTION mcm.raise_alert(p_role text, p_kind text, p_record_type text, p_record_id uuid)
RETURNS integer
LANGUAGE sql
SET search_path = pg_catalog
AS $$
    WITH inserted AS (
        INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
        SELECT u.id, p_kind, p_record_type, p_record_id
          FROM mcm.app_user u
          JOIN mcm.app_user_role r ON r.user_id = u.id AND r.role = p_role
         WHERE u.status = 'active'
        RETURNING 1)
    SELECT count(*)::integer FROM inserted;
$$;

-- New sign-in history events (AUD-10): a sign-in by an account without access, a request for
-- access, and a wrong access code. Approvals and declines are in the change log.
ALTER TABLE audit.access_log DROP CONSTRAINT access_log_action_check;
ALTER TABLE audit.access_log ADD CONSTRAINT access_log_action_check CHECK (action IN (
    'view', 'view-file', 'download', 'search', 'case-lookup', 'report',
    'export', 'sign-in', 'sign-out', 'session-timeout', 'access-denied',
    'sign-in-refused', 'access-request', 'access-code-wrong'));

INSERT INTO mcm.setting (name, value) VALUES ('access_code_days', '7')
ON CONFLICT (name) DO NOTHING;
