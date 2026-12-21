# MCM Case Manager: instructions for Claude Code

A case management system for Missing Children Minnesota (MCM), a small all-volunteer nonprofit
(1–10 users). Start with `docs/plan.md`; requirements are in `docs/requirements.md` (IDs such as
PER-4 or SEC-2), the data model in `docs/data-model.md`.

## Non-negotiable rules

- **Synthetic data only.** Never put real names, contact details, case facts or files about
  real people in code, tests, fixtures, seed data, docs, issues, commit messages or screenshots.
  If something looks like real client data, stop and ask.
- **Never connect to, query, or read a production database, backup, or production log**, and
  never ask for production credentials. Reproduce problems with synthetic data.
- **No AI in the product.** No AI libraries, services, SDKs, or features (summaries,
  suggestions, extraction, classification). No calls to external services except the sign-in
  providers (Microsoft, Google, Apple), mail, backup storage, the malware scanner's
  once-a-day signature download from ClamAV (its container only; nothing about MCM is sent), and
  OpenTelemetry export over OTLP to a collector run by MCM or Rocky (never a vendor's service;
  off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set; see `docs/plan.md` section 4).
- **No third-party front-end assets**: no CDNs, web fonts, analytics or telemetry. Everything
  the browser loads is served by the app.
- **Logs and telemetry never contain client data**: record IDs only in logs, never names,
  narratives or file contents. Spans and metrics the app adds carry fixed words and counts only
  (`McmTelemetry`); never log or tag search text, an exception's message, or an access-log
  detail. `TelemetryLeakTests` must keep passing.
- Authorization (roles, case-level access, source-protected tips) is enforced on the server in
  the business and data layers, never only in the UI.
- **Audit is never optional.** Every new table gets the change-log trigger in its migration;
  every data-layer transaction sets `app.user_id` and `app.request_id`; every new screen that
  shows a record, file, search, report or export writes to the access log (reading reference
  lists such as lookup values and tags is not logged: they hold no client data; editing them is
  recorded in the change log like every table). Never grant the
  application's login rights to change the `audit` schema. The one exception, approved by Rocky:
  the application login may call `mcm.apply_retention` (which replaced `mcm.reduce_cases`), the
  Director-only procedure that records a destruction under the retention policy (RET-3) and purges
  the destroyed records' audit entries.
  No other exception may be added. See `docs/data-model.md` "Audit".

## Stack

.NET 10, CSLA .NET 11 (preview until it ships; version pinned in `Directory.Packages.props`),
Blazor Web App (Interactive Server only; no WebAssembly), PostgreSQL 18
via Npgsql with plain SQL and numbered migrations, sign-in with Microsoft, Google or Apple accounts
(roles from our own database, never from the provider), MSTest with a
real PostgreSQL. See `docs/plan.md` section 2.

## CSLA: use the csla-mcp server

The csla-mcp MCP server is the authority on how to use CSLA here. Training data and memory
mostly reflect older CSLA versions; don't trust them for CSLA 11.

- **Before writing or changing CSLA code** (business objects, properties, rules, authorization
  rules, data portal operations, commands, child lists, Blazor binding, configuration), search
  csla-mcp with `version: 11`, fetch the relevant documents, and follow them. Do this for every
  stage and every new kind of object, not once per session.
- **In code review**, check CSLA usage against csla-mcp, and say in the review which documents
  were consulted.
- **Subagents** that write or review CSLA code get this same instruction in their prompt.
- **If csla-mcp has nothing for a CSLA 11 feature**, use the CSLA repository's
  `docs/Upgrading to CSLA 11.md`, `releasenotes.md` and `docs/analyzers/`, plus the analyzer
  messages from the build. Never guess an API, and tell Rocky what csla-mcp was missing so it
  can be added.
- Treat CSLA analyzer warnings as errors to fix, not to suppress.

CSLA 11 conventions (confirm details in csla-mcp): business classes with data portal
operations are `partial` (CSLA0024); use operation attributes (`[Fetch]`, `[FetchChild]`,
...), never legacy `DataPortal_*` names; use `[CslaImplementProperties]` and not-null properties
for non-nullable types, loading every not-null child on every create/fetch path (CSLA0033); use
`[DataPortalExtensions]` for typed data portal calls.

## Build, test and code conventions

- `dotnet build Mcm.CaseManager.slnx` (warnings are errors) and `dotnet test Mcm.CaseManager.slnx`
  (needs Docker: the tests start PostgreSQL 18 with Testcontainers). Local setup is in `README.md`.
- Schema changes are a new numbered file in `src/Mcm.CaseManager.Dal.Postgres/Migrations/`;
  never edit an applied migration (startup refuses a changed checksum). Every new `mcm` table
  ends with `SELECT mcm.enable_standard_triggers('mcm.<table>');` (change log, no-truncate,
  row stamps); `MigrationTests` fails otherwise.
- Data access goes through `DbSessionFactory.BeginAsync` so `app.user_id` and `app.request_id`
  are set; nested calls join the ambient session. Case visibility comes from
  `mcm.can_see_case` / `mcm.can_edit_case` in SQL, never from the principal's claims alone.
- Times are stored in UTC; show dates and build case and inquiry numbers with `McmTime`
  (America/Chicago).

## Workflow

- Every change is a branch and a pull request, built in a git worktree (`../mcm-casemanagement-wt/`).
- Every deploy raises `<Version>` in `Directory.Build.props` (patch for fixes, minor for new
  features) and tags the image with that number; the version shows at the foot of every page.
- Work in the stages listed in `docs/plan.md` section 5; reference requirement IDs in pull
  requests.
- `private/` (gitignored, main checkout only) holds source documents from MCM. Read them for
  context; never copy them into tracked files.
