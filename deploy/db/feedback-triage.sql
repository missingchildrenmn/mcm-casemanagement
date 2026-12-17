-- MCM Case Manager: the triage agent's database login, for feedback from testing.
--
-- Run once for each development or test database (only those), after the migrations have created
-- mcm.feedback (0049), as the server's admin role (a superuser, or on Azure the admin, which
-- bootstrap-managed.sql made a member of mcm_owner):
--
--   psql "host=<server> dbname=mcm user=<admin>" -v triage_password=... -f feedback-triage.sql
--
-- mcm_triage can read mcm.feedback and change only its status, issue_url and reply; nothing
-- else in the database. Its changes are in the change log under its own login. It refuses to run
-- on a pilot or production database. See deploy/runbooks/feedback-triage.md.

\set ON_ERROR_STOP on

SELECT lower(btrim(coalesce(
           (SELECT nullif(substr(c, length('mcm.environment=') + 1), '')
              FROM pg_catalog.pg_db_role_setting s
              JOIN pg_catalog.pg_database d ON d.oid = s.setdatabase
             CROSS JOIN LATERAL unnest(s.setconfig) AS c
             WHERE d.datname = current_database() AND s.setrole = 0 AND c LIKE 'mcm.environment=%'),
           CASE WHEN to_regclass('public.mcm_environment') IS NOT NULL
                THEN (SELECT nullif(name, '') FROM public.mcm_environment) END,
           ''))) IN ('development', 'test') AS environment_ok \gset
\if :environment_ok
\else
  DO $$BEGIN RAISE EXCEPTION 'feedback triage is only for development and test databases'; END$$;
\endif

SELECT current_database() AS db \gset
-- A role belongs to the whole server: create it once, then grant it each test database.
SELECT NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'mcm_triage') AS create_role \gset
\if :create_role
CREATE ROLE mcm_triage LOGIN PASSWORD :'triage_password';
\endif
GRANT CONNECT ON DATABASE :"db" TO mcm_triage;

SET ROLE mcm_owner;
GRANT USAGE ON SCHEMA mcm TO mcm_triage;
GRANT SELECT ON mcm.feedback TO mcm_triage;
GRANT UPDATE (status, issue_url, reply) ON mcm.feedback TO mcm_triage;
RESET ROLE;
