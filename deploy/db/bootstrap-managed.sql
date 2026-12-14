-- MCM Case Manager: one-time database bootstrap on a managed PostgreSQL server whose admin
-- role is not a superuser (Azure Database for PostgreSQL flexible server). Same roles and
-- database as bootstrap.sql; read that file's notes first.
--
--   psql "host=<server> dbname=postgres user=<admin> sslmode=require" \
--     -v owner_password=... -v app_password=... -v environment=test -f bootstrap-managed.sql
--
-- Differences from bootstrap.sql:
--   * the admin joins mcm_owner, because only a member may create a database owned by it;
--   * mcm_owner gets CREATE on the public schema, which Azure gives to its own admin role;
--   * such servers refuse ALTER DATABASE ... SET for a custom setting, so the environment goes
--     into the one-row table public.mcm_environment, owned by mcm_owner, readable by mcm_app
--     (DatabaseInfo.GetEnvironmentAsync reads it when the database setting is missing);
--   * allow the pg_trgm and unaccent extensions on the server first (Azure: server parameter
--     azure.extensions = PG_TRGM,UNACCENT); the first migration creates them.

\set ON_ERROR_STOP on

-- Check the environment before creating anything, so a typo doesn't leave half a bootstrap.
SELECT lower(btrim(:'environment')) IN ('development', 'test', 'pilot', 'production') AS environment_ok \gset
\if :environment_ok
\else
  DO $$BEGIN RAISE EXCEPTION 'environment must be development, test, pilot or production'; END$$;
\endif

CREATE ROLE mcm_audit NOLOGIN;
CREATE ROLE mcm_owner LOGIN PASSWORD :'owner_password';
CREATE ROLE mcm_app LOGIN PASSWORD :'app_password';
GRANT mcm_audit TO mcm_owner;
GRANT mcm_owner TO CURRENT_USER;

CREATE DATABASE mcm OWNER mcm_owner;
REVOKE ALL ON DATABASE mcm FROM PUBLIC;
GRANT CONNECT, TEMPORARY ON DATABASE mcm TO mcm_app;
ALTER DATABASE mcm SET timezone = 'UTC';

\connect mcm
-- Azure gives the public schema to its admin role instead of the database owner; give the owner
-- back what it has on a plain server (the migrations create pg_trgm and unaccent there).
-- Servers before PostgreSQL 15 also let everyone create objects there: take that away, so the
-- application's login can never create unaudited tables or functions.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT CREATE ON SCHEMA public TO mcm_owner;
SET ROLE mcm_owner;
-- Deliberately outside the migrations and without the change-log trigger: it exists before the
-- audit schema does, and only the owner login (which can also rewrite any database setting) can
-- change it. Like the database setting it replaces, it is set once at bootstrap.
CREATE TABLE public.mcm_environment (
    one  boolean PRIMARY KEY DEFAULT true CHECK (one),
    name text NOT NULL CHECK (name IN ('development', 'test', 'pilot', 'production'))
);
INSERT INTO public.mcm_environment (name) VALUES (lower(btrim(:'environment')));
REVOKE ALL ON public.mcm_environment FROM PUBLIC;
GRANT SELECT ON public.mcm_environment TO mcm_app;
RESET ROLE;
