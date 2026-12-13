# Research: similar systems and requirements

December 2026. What comparable systems and rules taught us, and how each finding shows up in
[requirements.md](requirements.md) and [data-model.md](data-model.md). Third-party descriptions
of commercial products come from review sites and vendor pages; verify before relying on them.

## Open-source case management

### Primero (UNICEF)

An open-source case management platform for child protection and gender-based-violence
services, used in dozens of countries. Its workflow covers registration, assessment, case
planning, referrals and transfers, and closure. It keeps several record types apart, including
**cases** (an individual being served), **incidents**, and **tracing requests** (someone asking
for help finding a person), and supports family tracing and reunification with configurable
matching. It also has manager dashboards and approval steps.

What we take:

- Keep "someone asked for help" (MCM's **inquiry**) separate from "accepted work" (MCM's
  **case**), as MCM's document already insists. Primero's tracing request is a close parallel
  to an MCM inquiry about a missing person.
- Supervisor approvals on intake decisions and closure (CASE-2, CASE-7).
- Referrals as first-class records with status and outcome (REF-1).
- What we don't take: Primero's fully configurable forms. They suit an organization with
  staff to configure them; for MCM, a fixed schema with admin-maintained lookup lists
  (ADM-1) is the right size.

Sources: [primero.org](https://primero.org/), [Primero CPIMS+ user guide](https://support.primero.org/books/primeroIMS/PrimeroCPIMSUserGuide/master/UsersGuide.html),
[Primero administration guide](https://support.primero.org/books/primeroIMS/PrimeroAdminGuide/master/PrimeroAdministrationandConfigurationGuide.html),
[Digital Public Goods registry entry](https://digitalpublicgoods.net/registry/primero.html).

### CiviCase (CiviCRM)

CiviCRM's case component. A case is a container of activities; case types can define a
timeline of expected activities, so follow-ups are scheduled automatically. It distinguishes
**case roles** (someone's part in one case, such as case coordinator) from **relationships**
(standing ties between people, such as parent or spouse), and its newer extension ties roles to
the case itself to avoid a growing web of relationships.

What we take:

- `case_participant` (role on a case) separate from `person_relationship` (standing tie):
  MCM's "Contact-Case Role" table, with CiviCase's distinction.
- Activities as the backbone of the case timeline (CASE-9).
- Follow-up task templates when a case opens or changes status (CASE-10, later).

Sources: [CiviCase: what you need to know](https://docs.civicrm.org/user/en/latest/case-management/what-you-need-to-know/),
[Case Roles extension background](https://civicrm.org/node/10182).

## Commercial case management for small nonprofits

Products aimed at small nonprofits include CharityTracker (listed from about $20 per user per
month), Sumac, Apricot (Bonterra), CaseWorthy, Penelope (Bonterra), and Salesforce Nonprofit
Cloud. Common features: intake, case notes, referrals, assessments, reporting, role-based
permissions. Reviews note that audit trails and file handling vary a lot between products, and
that Salesforce-style platforms get complex for small teams.

What we take:

- The feature set is well established; MCM's document already covers it. The differences
  that matter for MCM are **AI features bundled into the product**, **data portability**, and
  **audit detail**, which MCM's document also flags (its option D).
- Full data export in an open format (ADM-3), so MCM is never locked in, whatever it uses.

Sources: [Capterra: social work case management for small businesses](https://www.capterra.com/social-work-case-management-software/s/small-businesses),
[Donorbox: case management software for nonprofits](https://donorbox.org/nonprofit-blog/case-management-software),
[TechSoup: choosing nonprofit case management software](https://blog.techsoup.org/en-ca/posts/how-to-choose-the-right-nonprofit-case-management-software).

## Missing-persons systems

- **NCMEC** consolidated its case management on a low-code platform (entellitrak). Its case
  managers support families and law enforcement.
- **NamUs** is the national missing and unidentified persons database; families can enter and
  follow cases there.
- **ICMP's iDMS** handles missing-persons programs at very large scale.

None of these is a tool for a small family-support nonprofit, and MCM is not replacing any of
them. What we take: record their **case numbers** as external references on an MCM case
(CASE-6), so FSPs can work alongside them, and keep MCM's role as support and referral, not
investigation. Minnesota also has an Office for Missing and Murdered Indigenous Relatives,
which offers case support to families: a likely entry in the referral agencies list (REF-3).

Sources: [NamUs](https://namus.nij.ojp.gov/),
[NCMEC case management system (KMWorld)](https://www.kmworld.com/Articles/News/KM-In-Practice/Case-management-system-helps-MCMEC-protect-children-119376.aspx),
[ICMP data systems](https://icmp.int/?p=37925),
[Minnesota MMIR office: case support for families](https://dps.mn.gov/divisions/ojp/mmir/Pages/services.aspx).

## Rules for victim-service data

### VOCA confidentiality (28 CFR 94.115)

Organizations funded under the federal Victims of Crime Act may not require a victim to consent
to release of their information as a condition of services, and may not share personally
identifying information to meet reporting, evaluation or data-collection requirements. Hashing
or encrypting identifiers doesn't exempt them. Reporting to funders is done with aggregate,
non-identifying data.

MCM receives no VOCA funding, so this doesn't apply legally. MCM is nevertheless very strict
about confidentiality, and these rules are a good standard for an organization like it, so we
design to them anyway:

- Consent is not a condition of service in general. MCM requires a signed consent form only
  for the services that make a case public (search assistance, flyers, alerts, social media),
  where sharing the person's information is the service itself (PER-9, CASE-27 to CASE-29).
- Funder and board reports are aggregate and de-identified (RPT-3, RPT-5).
- Identifiable exports are a separate, audited permission (ADM-3).

Sources: [28 CFR 94.115 (Cornell LII)](https://www.law.cornell.edu/cfr/text/28/94.115),
[eCFR part 94](https://www.ecfr.gov/current/title-28/chapter-I/part-94).

### HUD "comparable database" for victim service providers

Victim service providers funded by HUD may not enter client data into shared homeless-services
databases (HMIS). They use a "comparable database" instead: a relational database whose data
stays accessible only to the provider, with unique user credentials and HMIS-level privacy and
security. NNEDV's guidance stresses that the provider, not a vendor, controls who can see
client information.

MCM is probably not HUD-funded, but this is the closest established standard for a small
organization holding sensitive data about vulnerable people, and it supports this project's
approach: MCM controls the system and decides who sees what (SEC-1, SEC-2), and the data is
relational and exportable.

Sources: [NNEDV: Comparable Database 101](https://www.techsafety.org/comparable-database-101),
[NNEDV: choosing a comparable database](https://nnedv.org/wp-content/uploads/2019/07/Library_General_Choosing_Comparable_Database.pdf),
[FY 2024 HMIS Comparable Database Manual](https://community-services.unl.edu/sites/unl.edu.cas.ccfl.community-services/files/media/file/FY-2024-HMIS-Comparable-Database-Manual.pdf),
[NCCEH: comparable databases](https://ncceh.org/datacenter/comparable).

## KidsIdKit

MCM's existing volunteer-built app ([missingchildrenmn/KidsIdKit](https://github.com/missingchildrenmn/KidsIdKit),
GPL-3.0) helps parents keep a digital ID record for each child: details, physical description,
distinguishing features, photos, medical notes, care providers, family, friends and social
media accounts. It is Blazor (shared Razor components) with a .NET MAUI Blazor Hybrid mobile
app and a Blazor WebAssembly host, and it exports a PIN-protected data file and a per-child PDF.

What we take:

- The same Razor/Blazor skills, so KidsIdKit's contributors could help maintain this system.
- MCM's color palette (USE-5).
- KidsIdKit's child record is a good checklist for the missing-person profile (CASE-5).
- A family's KidsIdKit PDF or export can be attached to a case as a document (DOC-6). Importing
  it into structured fields is a possible later feature.
- What we don't take: the mobile app model. KidsIdKit keeps data on the parent's device; this
  system must keep data off volunteers' devices (SEC-7), so it is a server-rendered web app.
