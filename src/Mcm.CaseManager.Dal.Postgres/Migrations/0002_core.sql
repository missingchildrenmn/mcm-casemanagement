-- Application schema, users and roles, settings, data-protection keys.
-- (data-model.md "Conventions" and "Users, access and audit")

CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE EXTENSION IF NOT EXISTS unaccent;

CREATE SCHEMA mcm AUTHORIZATION mcm_owner;
REVOKE ALL ON SCHEMA mcm FROM PUBLIC;
GRANT USAGE ON SCHEMA mcm TO mcm_app;

-- The application login reads and writes rows; it can't create, alter or drop anything, and it
-- isn't the owner of any table, so it can't disable or drop the audit triggers.
ALTER DEFAULT PRIVILEGES FOR ROLE mcm_owner IN SCHEMA mcm
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO mcm_app;
ALTER DEFAULT PRIVILEGES FOR ROLE mcm_owner IN SCHEMA mcm
    GRANT USAGE, SELECT ON SEQUENCES TO mcm_app;
ALTER DEFAULT PRIVILEGES FOR ROLE mcm_owner IN SCHEMA mcm
    GRANT EXECUTE ON FUNCTIONS TO mcm_app;

-- created_at/created_by/updated_at/updated_by on every table, filled in by the database from the
-- transaction's app.user_id, so no code path can forget them. They're a convenience for display;
-- the change log is the record.
CREATE FUNCTION mcm.set_row_stamps()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_user uuid := nullif(current_setting('app.user_id', true), '')::uuid;
BEGIN
    IF TG_OP = 'INSERT' THEN
        NEW.created_at := clock_timestamp();
        NEW.created_by := v_user;
    ELSE
        NEW.created_at := OLD.created_at;
        NEW.created_by := OLD.created_by;
    END IF;
    NEW.updated_at := clock_timestamp();
    NEW.updated_by := v_user;
    RETURN NEW;
END
$$;

-- Every application table is created through this: it adds the row stamps and the change log.
CREATE FUNCTION mcm.enable_standard_triggers(p_table regclass, VARIADIC p_exclude text[] DEFAULT '{}')
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    EXECUTE format('CREATE TRIGGER aa_row_stamps BEFORE INSERT OR UPDATE ON %s '
                   'FOR EACH ROW EXECUTE FUNCTION mcm.set_row_stamps()', p_table);
    PERFORM audit.enable_change_log(p_table, VARIADIC p_exclude);
END
$$;
REVOKE ALL ON FUNCTION mcm.enable_standard_triggers(regclass, text[]) FROM PUBLIC, mcm_app;

-- Users of the app. Sign-in accounts, access requests and second factors are added in stage 7
-- (requirements ADM-2, ADM-5 to ADM-10, SEC-1). The link to the user's own person record is
-- added with people in stage 2.
CREATE TABLE mcm.app_user (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    display_name  text NOT NULL CHECK (btrim(display_name) <> ''),
    notice_email  text,
    status        text NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'disabled')),
    last_sign_in  timestamptz,
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid
);
SELECT mcm.enable_standard_triggers('mcm.app_user');

-- Roles and permissions come from here, never from the sign-in provider (ADM-8).
CREATE TABLE mcm.app_user_role (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    user_id     uuid NOT NULL REFERENCES mcm.app_user (id),
    role        text NOT NULL CHECK (role IN (
                    'director', 'intake', 'case_worker', 'administrator', 'reporter',
                    'download', 'export')),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    UNIQUE (user_id, role)
);
SELECT mcm.enable_standard_triggers('mcm.app_user_role');

CREATE TABLE mcm.setting (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE,
    value       text NOT NULL,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.setting');

-- ASP.NET Core data-protection keys, so the app can restart or move without signing everyone
-- out (MNT-4). The key XML is secret, so it is never copied into the change log.
CREATE TABLE mcm.data_protection_key (
    id             uuid PRIMARY KEY DEFAULT uuidv7(),
    friendly_name  text,
    xml            text NOT NULL,
    created_at     timestamptz NOT NULL,
    created_by     uuid,
    updated_at     timestamptz NOT NULL,
    updated_by     uuid
);
SELECT mcm.enable_standard_triggers('mcm.data_protection_key', 'xml');

-- Role checks used by every access filter. The database is the source of truth for roles
-- (ADM-8), so filters ask it directly instead of trusting the caller's claims.
-- A case worker has every intake ability, and a Director has every case worker ability.
CREATE FUNCTION mcm.user_has_role(p_user uuid, p_role text)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1
          FROM mcm.app_user u
          JOIN mcm.app_user_role r ON r.user_id = u.id
         WHERE u.id = p_user
           AND u.status = 'active'
           AND (r.role = p_role
                OR (p_role = 'intake' AND r.role IN ('case_worker', 'director'))
                OR (p_role = 'case_worker' AND r.role = 'director')))
$$;
