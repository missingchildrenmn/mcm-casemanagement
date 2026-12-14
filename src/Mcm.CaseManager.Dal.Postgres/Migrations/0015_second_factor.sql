-- Stage 7 (second part): the app's own second factor (SEC-1). After the provider sign-in, a user
-- confirms with a passkey or an authenticator-app code registered in the app; they register one
-- the first time they sign in after approval, and the Administrator can reset it. Accounts in
-- MCM's own Microsoft 365 organization skip it while the setting below is on.
-- data-model.md "Users, access and audit".

-- A user's passkey or authenticator app (SEC-1). A passkey keeps its credential id, public key
-- and signature counter; an authenticator app keeps its secret, encrypted by the app (ASP.NET
-- Data Protection), and the last time step accepted, so a code can't be used twice. The secret
-- is left out of the change log.
CREATE TABLE mcm.user_credential (
    id             uuid PRIMARY KEY DEFAULT uuidv7(),
    user_id        uuid NOT NULL REFERENCES mcm.app_user (id),
    kind           text NOT NULL CHECK (kind IN ('passkey', 'authenticator_app')),
    name           text NOT NULL CHECK (btrim(name) <> '' AND length(name) <= 100),
    credential_id  bytea,
    public_key     bytea,
    sign_count     bigint,
    secret         bytea,
    last_step      bigint,
    last_used      timestamptz,
    created_at     timestamptz NOT NULL,
    created_by     uuid,
    updated_at     timestamptz NOT NULL,
    updated_by     uuid,
    CHECK ((kind = 'passkey' AND credential_id IS NOT NULL AND public_key IS NOT NULL
                AND sign_count IS NOT NULL AND secret IS NULL AND last_step IS NULL)
        OR (kind = 'authenticator_app' AND secret IS NOT NULL
                AND credential_id IS NULL AND public_key IS NULL AND sign_count IS NULL))
);
CREATE UNIQUE INDEX user_credential_credential_id_idx ON mcm.user_credential (credential_id)
    WHERE credential_id IS NOT NULL;
CREATE INDEX user_credential_user_idx ON mcm.user_credential (user_id);
SELECT mcm.enable_standard_triggers('mcm.user_credential', 'secret');

-- Whether the user may set up a second factor at their next sign-in (SEC-1). Open for a new user
-- until their first sign-in, and again after the Administrator's reset; closed by a setup or by a
-- sign-in that skipped the step (MCM's Microsoft 365), so a user without a second factor can't
-- have one set up later by whoever holds another of their sign-in accounts.
ALTER TABLE mcm.app_user ADD COLUMN second_factor_setup_open boolean NOT NULL DEFAULT true;

-- A wrong authenticator-app code (SEC-1). Five in an hour lock the code out for that user and
-- alert the Administrators; a passkey still works.
CREATE TABLE mcm.second_factor_failure (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    user_id     uuid NOT NULL REFERENCES mcm.app_user (id),
    at          timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE INDEX second_factor_failure_user_idx ON mcm.second_factor_failure (user_id, at);
SELECT mcm.enable_standard_triggers('mcm.second_factor_failure');

-- An Administrator's alert for a second-factor lockout, and a Directors' alert for a reset
-- (ADM-10), each linked to the user.
ALTER TABLE mcm.alert DROP CONSTRAINT alert_kind_check;
ALTER TABLE mcm.alert ADD CONSTRAINT alert_kind_check
    CHECK (kind IN ('access_change', 'access_lockout', 'second_factor_lockout', 'second_factor_reset'));

-- A wrong second-factor code in the sign-in history (AUD-10). Registering and resetting a
-- second factor are in the change log.
ALTER TABLE audit.access_log DROP CONSTRAINT access_log_action_check;
ALTER TABLE audit.access_log ADD CONSTRAINT access_log_action_check CHECK (action IN (
    'view', 'view-file', 'download', 'search', 'case-lookup', 'report',
    'export', 'sign-in', 'sign-out', 'session-timeout', 'access-denied',
    'sign-in-refused', 'access-request', 'access-code-wrong', 'second-factor-wrong'));

-- SEC-1's exception: accounts in MCM's Microsoft 365 organization (its tenant id is a deployment
-- setting) skip the app's second factor. Turned off if MCM stops requiring MFA there.
INSERT INTO mcm.setting (name, value) VALUES ('second_factor_skip_mcm_tenant', 'true')
ON CONFLICT (name) DO NOTHING;
