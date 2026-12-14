-- MCM Case Manager: one-time database bootstrap.
--
-- Run once per PostgreSQL server, as a superuser or the server's admin role, with psql:
--
--   psql -v owner_password=... -v app_password=... -v environment=development -f bootstrap.sql
--
-- `environment` is development, test, pilot or production. The synthetic data generator
-- refuses to run unless it is development or test (requirements AI-4), and the app shows a
-- "synthetic data" banner everywhere except production.
--
-- Three roles:
--   mcm_owner  logs in to run migrations; owns the application schema (mcm).
--   mcm_audit  cannot log in; owns the audit schema and its functions. mcm_owner is a member
--              only so migrations can create audit objects owned by it.
--   mcm_app    the application's runtime login. It can read and write application tables but
--              has no rights to change anything in the audit schema (data-model.md "Audit").

\set ON_ERROR_STOP on

CREATE ROLE mcm_audit NOLOGIN;
CREATE ROLE mcm_owner LOGIN PASSWORD :'owner_password';
CREATE ROLE mcm_app LOGIN PASSWORD :'app_password';
GRANT mcm_audit TO mcm_owner;

CREATE DATABASE mcm OWNER mcm_owner;
REVOKE ALL ON DATABASE mcm FROM PUBLIC;
GRANT CONNECT, TEMPORARY ON DATABASE mcm TO mcm_app;

ALTER DATABASE mcm SET mcm.environment = :'environment';
ALTER DATABASE mcm SET timezone = 'UTC';
