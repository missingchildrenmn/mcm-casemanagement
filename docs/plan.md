# Plan

Draft, December 2026. Requirements are in [requirements.md](requirements.md), the data model in
[data-model.md](data-model.md), background research in [research.md](research.md).

## 1. Approach

MCM's planning document compares four routes: SharePoint Lists + Power Apps, Dataverse,
Access, and a commercial case-management product. This project is a fifth: **a small custom
web application with a PostgreSQL database, hosted outside Microsoft 365**.

Why it's worth trying:

- **The no-AI requirement.** MCM's document points out that the strong version, "no AI service
  can access case information", can't be met just by choosing SharePoint; it needs review of
  Copilot, search and agent settings in the tenant. Data that never goes into Microsoft 365's
  stores is out of those paths by design (requirements AI-1 to AI-5).
- **Case-level confidentiality.** Every case is visible only to its assigned people and the
  Director (requirements section 2). That is straightforward in our own code and data layer,
  and hard to do reliably with SharePoint lists.
- **The data is relational.** People, inquiries, intakes, cases, participants in roles,
  activities, tips and referrals are exactly what a relational database does well.
- **Cost.** No per-user licensing; low-cost hosting fits MCM's IT budget.

The proof of concept (POC) is built to become the real system: what it includes is built
production-quality, and it runs on synthetic data only until MCM decides to go live.

**Ownership.** MCM owns the system, its code, its hosting accounts and its data. For the
foreseeable future the technical owners are Rockford Lhotka and possibly other volunteers, as
with KidsIdKit. Runbooks and handover documentation are deliverables, not afterthoughts
(MNT-3, MNT-5), so another volunteer can take over.

## 2. Technology

Chosen for what the lead developer knows well, and because it is mainstream .NET that other
developers, including KidsIdKit's volunteers, can work on.

| Area | Choice | Why |
|---|---|---|
| Runtime | .NET 10 (LTS), C# | Long-term support through November 2028. |
| Business layer | CSLA .NET 11 (preview now: 11.0.0-beta.2; move to the release when it ships) | Business, validation and **authorization rules** per object and property: the role, case-assignment and protected-source rules live in one place and apply everywhere. CSLA 11 adds source generation in the `Csla` package itself: `partial` business classes get generated data portal dispatch (no reflection; stack traces and analyzers see the real calls), `[CslaImplementProperties]` generates properties, with **not-null properties** for non-nullable types, and `[DataPortalExtensions]` generates strongly typed data portal methods. Starting on 11 avoids a 10 → 11 upgrade later. |
| UI | Blazor Web App, **Interactive Server** rendering | All data stays on the server; nothing is cached on volunteers' personal devices (SEC-7). Works on phones, tablets and computers. Same Razor skills as KidsIdKit. |
| Styling | Bootstrap (from the Blazor template) with the MCM palette from KidsIdKit (`docs/colors.md`) | No third-party CDN (SEC-6); recognizably MCM (USE-5). |
| Database | PostgreSQL 18 | Real relational integrity; `pg_trgm` and `unaccent` for fuzzy name/alias search and duplicate warnings (PER-4, PER-5); full-text search; available everywhere (MNT-4). |
| Data access | DAL interfaces + Npgsql with plain SQL (Dapper for mapping); numbered SQL migrations applied at startup | Clear separation for CSLA's data portal; access filtering visible in the SQL; schema changes reviewed as SQL. |
| Audit | Change log written by PostgreSQL triggers (every insert, update, delete, whatever made it), access log written by the application, both in a separate `audit` schema the application can't alter, with a hash chain | A real record of every change that application bugs or manual fixes can't skip, plus who looked at what (AUD-1 to AUD-8; data-model.md "Audit"). |
| Files | Behind an `IDocumentStore` interface; the first implementation stores bytes in PostgreSQL (separate table, streamed); 100 MB per-file limit | One backup covers records and files together, uploads and destruction are transactional, and the container keeps no files (MNT-4). About 2 GB a year at MCM's volumes. If files outgrow the database (about 50 GB, or regular video), a second implementation moves the bytes to object storage without touching the rest of the app (data-model.md "Documents"). |
| Sign-in | ASP.NET Core external sign-in with Microsoft accounts (any organization or personal; OpenID Connect, `common` endpoint), Google and Apple (aspnet-contrib's Apple provider); the app's own passkeys or authenticator-app codes as the second factor, except for accounts in MCM's own Microsoft 365 tenant, which already require MFA; roles and permissions from the app's database | MCM's nonprofit Microsoft 365 has only 10 accounts, so volunteers can't all get MCM accounts; people use accounts they already have instead (ADM-2); access is granted only by the Administrator's approval (ADM-5 to ADM-10); MFA doesn't depend on how a personal account is set up (SEC-1). No case data goes to the providers. A development-only sign-in with synthetic users is used until the provider registrations exist. Confirm .NET 10's passkey support and the Apple provider's .NET 10 release before stage 7. |
| Email files | MimeKit (`.eml`), MsgReader (`.msg`) | Show email headers, bodies and attachments (DOC-2) with no AI. |
| Tests | MSTest; real PostgreSQL in tests (Testcontainers); Playwright for a few end-to-end smoke tests, including a phone-sized viewport | Rules and permissions tested against the real database (MNT-2, SEC-2). |
| Synthetic data | A generator (Bogus) that fills a development database with realistic but fake people, cases, team members and languages | AI-4: never real data in development. Refuses to run against a production database. |
| Packaging | One stateless container image; Helm chart; Docker Compose file | Runs anywhere (MNT-4, section 6). |

## 3. Architecture

```mermaid
flowchart LR
    U[Volunteer's own phone,<br/>tablet or computer] -->|HTTPS| I[Ingress / reverse proxy]
    I --> A[MCM Case Manager<br/>one container:<br/>Blazor Server + CSLA]
    A -->|sign-in, identity only| E[Microsoft / Google / Apple<br/>accounts]
    A --> P[(PostgreSQL<br/>records, files, audit)]
    P -->|continuous backup,<br/>encrypted| B[(Offsite object storage)]
    A -->|content-free reminders| M[Mail]
```

The app runs as **one replica**. That's plenty for 10 users and avoids sticky-session
requirements for Blazor Server. Everything it needs comes from environment variables, and all
state (records, files, data-protection keys, settings) is in PostgreSQL.

Solution layout (to be created in stage 1):

| Project | Purpose |
|---|---|
| `Mcm.CaseManager` | Blazor Web App host: pages, sign-in, endpoints (file view/download), health checks, startup migrations. |
| `Mcm.CaseManager.Business` | CSLA business objects, rules, authorization rules, domain services. |
| `Mcm.CaseManager.Dal` | DAL interfaces and DTOs. |
| `Mcm.CaseManager.Dal.Postgres` | The PostgreSQL DAL and the SQL migrations. |
| `Mcm.CaseManager.SyntheticData` | Synthetic data generator (development and pilot only). |
| `Mcm.CaseManager.Tests` | Tests. |
| `deploy/` | Helm chart, Docker Compose, Azure instructions, runbooks. |

## 4. Privacy and no-AI controls

In the application:

- No AI libraries or services referenced; a test fails the build if one appears (AI-1).
- Case-level access enforced in the business layer and filtered in SQL for every query, report
  and export; tests prove a case worker cannot reach an unassigned case by any route (SEC-2).
- No third-party scripts, fonts, analytics or telemetry in the browser (SEC-6). No Application
  Insights SDK or other vendor telemetry library.
- Server telemetry (amended 2026-12-17, approved by Rocky): the app may export OpenTelemetry
  traces, metrics and logs over OTLP, only to a collector run by MCM (or, before go-live, by
  Rocky), and only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set; it is off otherwise. Before
  anything is exported (SEC-8): query strings are removed, database parameter values are never
  recorded (SQL text has placeholders only), exceptions go as type and stack frames without
  their message, and the app's own spans and metrics carry fixed words and counts, never names,
  search text or ids. A test fails if synthetic client names reach a span or log record
  (`TelemetryLeakTests`). Container logs (JSON on the console) follow the same rule and are kept
  30 days where the host collects them (Azure: a Log Analytics workspace).
- No-store caching headers, no browser storage, files viewed in the browser unless the user has
  the Download permission: volunteers' devices are personal and unmanaged (SEC-7, SEC-10).
- Logs carry record IDs, never names, narratives or file contents (SEC-8, AI-5).
- Reminder emails carry no client details (TASK-3).
- Small counts suppressed in de-identified reports (RPT-5).
- Two audit logs (AUD-1 to AUD-8): every write captured by database triggers, so no code path
  or manual fix escapes it; every meaningful read (opening a record, viewing or downloading a
  file, searching, reporting, exporting, being denied access) recorded by the application.
  Both append-only, in a schema the application's database login can't modify, with a hash
  chain to detect tampering.

Sign-in: people use their own Microsoft, Google or Apple accounts, so MCM can't require MFA or
managed devices through those providers. The app therefore asks for its own second factor (a
passkey or authenticator-app code, SEC-1), grants nothing until the Administrator approves a
request made with a one-time code (ADM-5 to ADM-7), and takes roles only from its own database
(ADM-8). The app-side controls above are designed for personal devices.

In hosting and operations:

- Network isolation: only the ingress can reach the app, only the app can reach the database,
  and the app can reach only the sign-in providers (Microsoft, Google, Apple), mail and backup
  storage. (Kubernetes network policies;
  Docker networks; Azure private networking, depending on the host.)
- The cluster that runs the POC (lhotkalake) also runs AI agents (RockBot, MCP servers) and is
  administered with AI-assisted tools. That is acceptable for the POC with synthetic data. If
  production runs there, the namespace must be isolated so that no AI agent, MCP server or
  AI-assisted session can reach it or its secrets, and that isolation documented and checked.
- Production database credentials, backup keys and host access are never available to an
  AI-assisted development session.
- Production problems are diagnosed from logs without client data and reproduced with synthetic
  data (AI-5).

## 5. Delivery stages

Each stage is a branch and a pull request with a code review. CSLA code is written and reviewed
against the csla-mcp server's CSLA 11 guidance (see CLAUDE.md), not from memory of older
versions. MCM's document defines Phases 0–6;
the stages below deliver its Phase 2 (minimum viable system) as the POC, then continue into its
Phase 3 and 4.

| Stage | Delivers | Requirements | MCM phase |
|---|---|---|---|
| 0 | This plan, requirements, data model (this pull request) | | 0–1 (in part) |
| 1 | Solution skeleton: projects, PostgreSQL + migrations, development sign-in with synthetic users and roles, **authorization framework** (roles, record-level access checks, tests), **audit**: change-log triggers with user and request context, a test that every table has the trigger, the access-log service, the hash chain and its verifier; synthetic data generator, build and test script (GitHub Actions once the repo is on GitHub), MCM styling, container image, Docker Compose for local development | AUD-1–3, AI-4, SEC-2, SEC-6–8 | 2 |
| 2 | People: create/edit, aliases, languages, contact methods with safe-contact flags, fuzzy search, duplicate warnings | PER-1–5, PER-10–11 | 2 |
| 3 | Inquiries and activities: simple main tab (date/time the only required field), inquiry types with optional detail tabs (help request and tip details), change of type keeps every tab's details, linked inquiries from one call, review lists; caller-history screen; "my work" screen; inquiry visibility | INQ-1–5, INQ-7–10, TIP-1, ACT-1–3, HOME-1–2 | 2 |
| 4 | Tasks; documents (upload including phone camera, view images/PDF/email files in the browser, Download permission, hashes), `IDocumentStore` with the PostgreSQL store, size limit | TASK-1–2, DOC-1–4, DOC-7–9, SEC-10 | 2 |
| 5 | Lookup-list administration, including the tag list (three levels, definitions, keywords, redundancy warnings) and the **tag picker**, built early on a demo page with synthetic tags so it can be tried before the case screens; audit search (both logs); History view on every record; access report for people and inquiries; sign-in history report; affiliations (volunteer, staff, board), protection of MCM people's client history, and the team directory with languages, skills, trainings and certifications (expiry reminders, position minimums set by Directors, compliance report), and team screenings (background checks) and reference letters with a Director overview, incidents and reprimands (Directors only), the member timeline and milestones, and "who speaks..." / "who has..." search | ADM-1, ADM-4, CASE-17, CASE-22, CASE-24–25, AUD-4, AUD-6, AUD-9 (people, inquiries), AUD-10, PER-12, TEAM-1–5, TEAM-8–20, TEAM-22–24, TEAM-26–30 | 2 |
| 6 | Deploy: Helm chart on lhotkalake (tailnet only) and a Docker Compose deployment; offsite encrypted backups with a set retention period; a tested restore; first runbooks | REL-1–2, REL-4, SEC-3–5, MNT-3–4 | 2 |
| **POC demo** | Walk MCM through the system with synthetic data on phones and computers, including a case worker trying the tag picker on their own phone; collect feedback | | 5 (in part) |
| 7 | Sign-in with Microsoft, Google and Apple accounts; request for access with an access code; the Administrator's approval screen with role and permission assignment; several accounts per user; passkey or authenticator-app second factor; access-change alerts to Directors (the provider registrations are made by Rocky or MCM's Executive Director) | ADM-2, ADM-5–10, SEC-1, AUD-10 | 3 |
| 8 | Intakes (from MCM's paper forms) and cases: assignments and case-level access, participants, profiles, external references, status history, closure approval, opening/closing categories, category changes with reasons, tags with history, adult/minor, publicity, signed consent forms for public-facing services (adults: signer's legal documents) with take-down tasks on withdrawal or closure, timeline, "linked to another case" notice, case access report | INQ-6, CASE-1–9, CASE-12–30, PER-9, TEAM-6–7, TEAM-21, TEAM-25, HOME-3, AUD-9 | 3 |
| 9 | Referrals, organizations, tips (inquiries of type tip: source protection; 48-hour intake window, then case workers; tips attached to more than one case; unattached tips list; activities on tips, passing tips to agencies, tip activity log; intake team attaches tips to any case through a limited case lookup, run automatically from the inquiry's "about" name, and passes them to the case's tip contacts; new tips alert the assigned case workers and Directors), alerts, background findings on case participants, PEPs (shared file, the Directors' consolidated file with case-independent notes and documents, summary and highlights, outside records, alerts with case numbers), cross-case match checks with the Directors' possible-connections review, related cases, person merge, vehicles, professionals' organization connections and the professional directory with shared notes, interpreter use on activities | REF-1–3, TIP-2–13, INQ-11, CASE-11, CASE-31, HOME-4, BGC-1–6, PEP-1–7, PEP-9–14, LINK-1–6, PER-6, PRO-1–2, PRO-4–7, ACT-4 | 3 |
| 10 | Reports with small-count suppression, tag reports, de-identified exports, full data export, content-free reminders, Director task view; volunteer hours (quick entry, offer from activities, reports); PEP reports and the printable consolidated file; professional contact report | RPT-1–6, ADM-3, TASK-3–4, VOL-1–6, PEP-8, PEP-15, PRO-3 | 4 |
| 11 | Relationships, do-not-disclose; malware scanning; access review report | PER-7–8, DOC-5, AUD-5 | 4 |
| 12 | Azure deployment tested; handover documentation; device policy; pilot with real users on synthetic data; usability fixes; go-live checklist; repo moved to MCM's GitHub organization | MNT-4–6, SEC-10 | 5–6 |
| Later | Back-entry of historical paper records (if MCM decides to; HIST-1–3 built: `0043_back_entry.sql`, `/cases/back-entry` for Directors, a box on new inquiries, the statistics and tag reports with or without them in `0044`); retention and destruction (built ahead of MCM's policy; nothing is due until the Administrator sets a period: periods, legal holds and the retention review in `0045_retention.sql`, RET-1, 2, 4, 7; statistics records counted in the reports in `0046_case_statistics.sql`, RET-9; closed cases reduced to statistics with the change log purged in `0047_reduce_cases.sql`, RET-3, 5, 8; inquiries, tips and team records destroyed or reduced in `0048_apply_retention.sql`); case task templates (CASE-10, built: `0042_case_task_templates.sql`); KidsIdKit files (DOC-6, built: accepted as documents, an export labelled as encrypted with the family's PIN; structured import not built) | HIST-1–3, RET-1–9, CASE-10, DOC-6 | 5+ |

Stages 1–6 are the POC. Real data goes in only after stage 12 and MCM's go-live decision.

Audit is not a stage of its own: the change log covers every table from stage 1 on, and each
stage that adds a screen also records its reads in the access log (AUD-2).

## 6. Hosting

Where production runs is undecided. The application is built so it can run on any of these,
and MCM can move it later (MNT-4):

| Target | How | Backups | Notes |
|---|---|---|---|
| **Kubernetes** (for example lhotkalake) | Helm chart; PostgreSQL via the CloudNativePG operator | Continuous WAL archiving + base backups to encrypted offsite object storage | POC and pilot run here. Production here needs a board-approved hosting agreement and the AI isolation in section 4. |
| **Docker Compose** (any single Linux host or VM, on-premises or cloud) | One compose file: app, PostgreSQL, reverse proxy with automatic TLS | A backup container doing continuous archiving (for example pgBackRest or WAL-G) to encrypted offsite object storage | Simplest to understand and hand over; a small cloud VM is inexpensive. |
| **Azure** | Azure Container Apps (or App Service) + Azure Database for PostgreSQL Flexible Server | Built-in point-in-time restore, plus a periodic encrypted copy offsite | Least to operate; MCM owns the account. Nonprofit credits may apply (to be checked). |
| Other clouds | The same container + any managed PostgreSQL | The provider's PostgreSQL backups | Not tested, but nothing ties the app to a host. |

Design rules that keep it portable:

- Configuration only through environment variables (connection string, sign-in provider settings, mail,
  public URL).
- No local files: records, files, settings and data-protection keys all live in PostgreSQL.
- Health and readiness endpoints for orchestrators and reverse proxies.
- Migrations run at startup and are safe to rerun.
- A runbook per target (deploy, upgrade, back up, restore, move).

Access: because volunteers use personal phones, tablets and computers, production is reachable
over public HTTPS behind sign-in (SEC-3). A tailnet-only setup would require
installing and managing VPN software on every personal device. The POC stays tailnet-only.

## 7. Risks

| Risk | Mitigation |
|---|---|
| Few technical volunteers | Mainstream stack, runbooks, handover documentation (MNT-3, MNT-5); code in MCM's GitHub organization; invite KidsIdKit contributors. |
| Personal, unmanaged devices | No data stored on devices, view-in-browser files, Download permission, session timeouts, device policy at onboarding (SEC-7, SEC-10). |
| Hosting on personal hardware (if lhotkalake) | Section 6: portable, so MCM can choose its own account at any time. |
| AI tools near the data | Section 4; production isolated from all AI-assisted tooling. |
| Re-identification from small numbers | Small-count suppression in all reports (RPT-5). |
| CSLA 11 is a preview during the POC | The version is pinned in central package management and updated deliberately with each preview, reading its release notes; CSLA 11 is expected to ship before go-live. |
| Scope creep toward a general CRM | Out-of-scope list in requirements.md; each stage tied to requirement IDs. |
| Data loss | Continuous offsite backups, quarterly restore tests (REL-1, REL-2). |
| Misuse or over-sharing by an authorized user | Case-level access, view auditing, quarterly access review (SEC-2, AUD-2, AUD-5). |

## 8. Decisions

| Decision | Status |
|---|---|
| Go ahead with a POC | In progress. |
| Repository | Public, in MCM's GitHub organization (missingchildrenmn/mcm-casemanagement). The code is open; client data never goes in the repository (synthetic data only). |
| License | MIT (see LICENSE). |
| Production hosting | Undecided; the app supports Kubernetes, Docker Compose and Azure (section 6). |
| Sign-in registrations | Needed by stage 7, made by Rocky or MCM's Executive Director: a Microsoft Entra app registration in MCM's tenant that accepts any Microsoft account (free); a Google OAuth client (free); Sign in with Apple, which needs an Apple Developer Program membership (99 USD a year; Apple offers fee waivers to nonprofits) and a public HTTPS address, so Apple sign-in may arrive with the production host rather than the tailnet-only POC. |
| Case closure approval | Recommended: case workers request closure and a Director approves it. With about 40 cases a year this adds little work, and it protects against a case being closed too early. It's a setting, so MCM can turn it off (CASE-7). |
| Product name | "MCM Case Manager" (working name); MCM's choice. |

## 9. MCM's answers (December 2026)

| Question | Answer | Where it went |
|---|---|---|
| Users | 5 named users now, possibly 10. Most are case workers or read-only. | Requirements section 1, 2 |
| Devices | Personal phones, tablets and computers (BYOD). | SEC-3, SEC-7, SEC-10, USE-1, DOC-8; section 6 |
| Volumes | About 100 inquiries and 40 cases a year, about 5 people per case. Historical entry undecided; if done, probably a couple of years. | Data model; HIST-1–3 |
| Microsoft 365 administration | MCM's Executive Director and/or Rocky. MCM's nonprofit tenant has only 10 accounts, so sign-in doesn't depend on it: people use their own Microsoft, Google or Apple accounts. | Section 8; ADM-2, ADM-5–10 |
| Sensitivity | Case-level isolation is required; all case records are sensitive; inquiries are less so. | Section 2 of requirements; CASE-8, INQ-7, HOME-3 |
| Retention | Under review; records currently kept indefinitely. Decided: open cases are never destroyed; closed cases are reduced to statistics after a period per closing category (default 20 years); other records have their own periods; PEP links and open related cases hold a closed case. | Section 4.14 of requirements; RET-1–4 later |
| Email capture | Manual uploads, not automatic gathering. | DOC-7 |
| Approvals | A 2–3 person intake team works together on new inquiries, cases, tips and repeat callers. Closure: open question → see section 8. | Intake team role; CASE-2, CASE-7, TIP-4 |
| Reports | All de-identified, board included. Case workers see their own cases; the Director sees all cases and details. | RPT-3, RPT-5; Director role |
| Budget | An IT budget that can cover low-cost hosting and backups; outside help is volunteer. | Section 6 |
| Ownership | MCM owns it; Rocky and other volunteers run it; runbooks and docs are essential. | Section 1; MNT-3, MNT-5, MNT-6 |
| VOCA funding | None, but MCM is very strict about confidentiality. | research.md; design unchanged |
| Current records | Almost entirely paper. | HIST-1–3; DOC-8 (photograph documents) |
| Intake forms | Provided December 2026. An intake is a type of inquiry; the form is filled in over one or more calls and goes on the case when accepted. | INQ-13, CASE-1 |
| Board access | Aggregate reports only. | Reporter role |
| Languages | English-only interface. Record clients' primary and other languages and interpreter needs; also the languages of case workers, board members and volunteers, since they sometimes interpret. | PER-11, TEAM-1–3, ACT-4, RPT-1 |
| Hosting | To be determined; must be able to run on Kubernetes, Azure, Docker Compose or other clouds. | Section 6; MNT-4 |

Still open:

1. Case closure approval (recommendation in section 8).
2. Retention policy (when adopted, stage "Later").
3. Whether to back-enter historical paper records, and how far back.
4. Production host.
