# Data model (logical)

Draft, December 2026. This is the logical model the requirements ([requirements.md](requirements.md))
call for. Table and column names will be settled when each area is built; this document is
updated as they are.

Expected size: about 100 inquiries, 40 cases and 200 people a year. Even with years of
back-entered history the database stays small, so the model favors clarity over performance
tricks.

## Overview

```mermaid
erDiagram
    PERSON ||--o{ CONTACT_METHOD : has
    PERSON ||--o{ PERSON_LANGUAGE : speaks
    PERSON ||--o{ PERSON_RELATIONSHIP : "related to"
    PERSON ||--o| MISSING_PERSON_PROFILE : "if a subject"
    PERSON ||--o{ INQUIRY : "contacted MCM"
    INQUIRY ||--o{ INTAKE : "assessed by"
    INTAKE ||--o| CASE : "may open"
    CASE ||--o{ CASE_PARTICIPANT : has
    PERSON ||--o{ CASE_PARTICIPANT : "takes part as"
    CASE_PARTICIPANT ||--o{ BACKGROUND_FINDING : has
    CASE ||--o{ CASE_ASSIGNMENT : "visible to"
    APP_USER ||--o{ CASE_ASSIGNMENT : "assigned"
    CASE ||--o{ EXTERNAL_REFERENCE : has
    CASE ||--o{ INQUIRY : "tips attached"
    CASE ||--o{ REFERRAL : makes
    INQUIRY ||--o{ ACTIVITY : has
    CASE ||--o{ ACTIVITY : has
    ORGANIZATION ||--o{ REFERRAL : receives
    DOCUMENT ||--o{ DOCUMENT_LINK : "linked by"
    TASK }o--|| APP_USER : "owned by"
    PERSON ||--o{ PERSON_AFFILIATION : "volunteer, staff, board..."
    PERSON ||--o{ PERSON_SKILL : has
    PERSON |o--o| APP_USER : "may be"
```

## Conventions

- **Keys**: every row has a UUID key (version 7, so keys sort by creation time). Names are never
  keys.
- **Human-readable numbers**: inquiries and cases also get a number people can say on the phone
  (`I-26-1212-01`, `26-1212-02`): the date in MCM's time zone and that day's sequence (see
  "Cases"). Back-entered records are numbered by their original date.
- **Table names**: logical names here; the physical name differs only where the logical name
  is an SQL reserved word (`case` is the table `mcm.case_file`).
- **Who and when**: every table has `created_at`, `created_by`, `updated_at`, `updated_by`.
  Users are referenced by their `app_user` row, not by name.
- **Event dates are separate from entry dates**: when something happened (received at,
  occurred at, opened at) is its own column, never the row's `created_at`, so paper records
  can be back-entered with their real dates (HIST-1).
- **Back-entered**: inquiries and cases carry a `back_entered` flag (HIST-1, HIST-3), set when the
  row is inserted and never changed (trigger `keep_back_entered`, migration `0043_back_entry.sql`);
  who entered it and when are the row's `created_by` and `created_at`. Built in `0043`:
  - A **case** is back-entered by a Director (`/cases/back-entry`, `BackEntryDal`): its paper
    number, checked for the YY-MMDD-NN form with a real date not still to come, written as the app
    writes numbers (24-0315-1 is 24-0315-01) and checked for duplicates (numbered from the day it
    opened when the file had none), the day it opened (stored as noon in MCM's time zone, or now if
    that is later), its category, missing-since (not after it opened) and reported dates. It opens with nobody assigned and a status
    history entry dated the day it opened. People, files (HIST-2: scans of the paper file are added
    as documents) and the rest go on the case as usual; it gets no opening tasks (CASE-10). Until it
    has closed in the app, a Director closing it can give the day its paper file says it closed (not
    before it opened, not in the future): it closes then, at once, with no closing tasks (CASE-10),
    and the status history entry carries that day; publicity still recorded as running gets its
    take-down tasks (CASE-30) as on any closure. Left empty, or by anyone else, it closes like any case.
  - An **inquiry** is back-entered by ticking the box when it is first saved (anyone who records
    inquiries: the intake team enters paper inquiries as it does new ones). It is numbered from its
    date received, as every inquiry is; saved as closed, it closed when it was received, in
    `closed_at` (which follows a corrected date received) and in its status history. Closed later in
    the app, it closes then.
- **Optimistic concurrency**: every editable row carries a version (PostgreSQL `xmin`); saving
  a stale copy is refused, not silently overwritten.
- **Status history**: inquiries, intakes, cases and referrals keep a `status_history`
  row for every status change (from, to, reason, who, when).
- **Audit**: every write is recorded by database triggers in `audit.change_log`, and the
  application records what users look at in `audit.access_log` (section "Audit"). The
  `created_*`/`updated_*` columns are a convenience for display; the change log is the record.
- **Lookup lists**: types, channels, dispositions, classifications, languages and so on are rows
  in admin-maintained lookup tables. Values in use are retired, never deleted.
- **Information source**: narrative facts (inquiry details, activities, tips) carry a source:
  caller-reported, documented, law-enforcement confirmed, MCM verified.
- **Access** (requirements section 2): a case and everything that belongs only to it are
  visible to its assigned users and Directors. Every query that returns case data filters on
  `case_assignment` in SQL; no query relies on the UI to hide rows.
- **No deletes in normal use**: records close, retire or merge. Permanent deletion happens only
  through retention destruction (RET-3), once MCM adopts a policy.

## Entities

### People

Built in stage 2 (migration `0004_people.sql`) except where marked later.

**person**: id, given name, family name (at least one of the two), date of birth or
approximate birth year (never both), gender, interpreter needed, notes, merged-into (for merged
duplicates, PER-6), do-not-disclose and its reason (PER-8, built in 0040). Do-not-disclose means the
person's whereabouts and contact details must not be shared (for example an adult who doesn't want
to be found); the reason is kept only while the flag is set. Whoever may change the person sets it
on the person form. It is shown wherever the person is shown: the person page (with the reason),
people search, the person picker, the duplicate warning, a case's participants, an inquiry's caller
and subjects, relationships, the professional and team directories, possible connections, the merge
page, files linked to the person, and the PEP list, file, records, notes and print. The flag is shown
to everyone who may see the person (`mcm.shows_do_not_disclose`), a team member included, since
whoever sees their contact details must know not to pass them on; the reason is client data, shown
only with the rest of it (so a team member's reason is for Directors, TEAM-9). The case lookup also
leaves out a flagged tip contact's work contacts ("ask the lead contact"), since it is where details
are passed on to callers. Lists that show only names for counting (the compliance and screening
reports) don't carry it. A merge keeps it: when the merged record was flagged, the kept
record is too, with both reasons (refused when the two together are over 2000 characters). The
case lookup marks a flagged subject or tip contact "(do not disclose)" after the name.

**person_alias**: person, name, kind (alias, nickname, former name, other). Searched like the
person's own name.

**language**: Administrator-maintained lookup list (name, sort order, retired), seeded with
English, Spanish and languages commonly spoken in Minnesota.

**person_language**: person, language, primary (at most one per person), can interpret,
notes. (PER-11, TEAM-2)

**contact_method**: person, kind (phone, email, address, social, other), value, safety
(`safe`, `unsafe`: never use it, or `unknown`: not confirmed, ask first), instructions ("texts
only", "no voicemail"), preferred, still in use (a number no longer in use stays on record,
since it still identifies a repeat caller), and a stored match value (a phone's digits, or
lower-case unaccented text) used by search and duplicate checks. Later: organization
connection (optional `person_organization`: set for a professional's work phone or email,
PRO-5).

Who may see and edit a person is decided in one place, `mcm.can_see_person` /
`mcm.can_edit_person`: for now the intake team, case workers and Directors (who search all
people to recognize repeat callers). What is recorded about a person as a client (date of birth,
gender, notes, other names, tasks, files, history) is further limited by
`mcm.can_see_client_data`, and changing the record follows the same rule (see "Protected
people" below). Later stages narrow `can_see_person` for people linked only to cases the user
can't see.

**Search and duplicate checks** (PER-4, PER-5) use `pg_trgm` and `unaccent` through
`mcm.search_text` (lower case, no accents) and `mcm.name_similarity` (trigram similarity,
also with the words sorted, so word order doesn't matter). Search matches names and other
names (similar or partial), phone digits whatever the formatting, and email text. A
duplicate warning needs a similar name or other name plus the same date of birth (or about the
same age), phone or email.

**person_relationship** (built in 0039): person A, person B, kind (parent, guardian, sibling,
partner, relative, friend, other), notes. Standing relationships between people, independent of
any case (PER-7). Parent and guardian read from A to B ("A is the parent of B", so B is "child of"
or "under the guardianship of" A); the others read both ways. Each kind is recorded once for a
pair, in either order (a unique index), so a parent or guardian relationship is refused when it or
its opposite is already recorded. "Other" needs a note saying how. A relationship
is client data about both people: it is shown, added or removed only when the user may see the
client data of both (`mcm.can_see_client_data`), so a relationship with one of MCM's own people
is for Directors, and nobody sees those on their own record. The person page lists them (each view
is logged against everyone named); a person's history includes them; the consolidated PEP file
lists them with the contact details. A merge (PER-6) drops the pair's relationships with each
other and folds a relationship of the same kind both records had with the same person (either way
round) into the kept one's row, notes kept (a trigger as the merge begins). A person's history
shows a relationship only when the reader may see the client data of both people it links. A Director may merge a record only when they may see
the client data of everyone it is related to (`mcm.can_merge_person`).

**consent** (built in 0019): a signed consent form (PER-9), the only consent or publicity permission MCM keeps:
case, subject (one of the case's subjects), signed by (another person on the case), relationship or
authority (parent, guardianship, conservatorship, power of attorney, court order, other, with a
note for other), signed on, notes, recorded by, verified by, verified at, withdrawn at, withdrawn
by, withdrawal note. Added in 0051 (CASE-32): validation method (notary, selfie with ID; empty until
validated), the notary block (date notarized, state, county, name, title, commission expiry; only for
a notarized form), and media restrictions given in writing (shown on the case and on publicity). The
selfie isn't stored. The signer's address, phone and email are their `contact_method` rows. Never deleted. A copy of the signed form, and for an adult the legal
documents behind the signer's authority, are documents linked to it through the record-file
columns (`team_kind` 'consent', so a file on a form stays only there; seen with the case, added by
whoever may change the case until the form is withdrawn) (CASE-20). It has no expiry.
**consent_covered_service** lists the services it covers (one row per service). Changing who it
is for, who signed it or when, their authority, the validation method or the notary block clears
the check, and no form counts without a validation method and a check. The take-down tasks a cleared check
made are cancelled when the form is checked again. `mcm.subject_is_adult` works out
adult or minor in SQL with the same rule as the business layer (CASE-18);
`mcm.consent_is_current` and `mcm.case_has_consent(case, service)` hold the CASE-28 rule. Most
services need no consent; see `publicity`.

**missing_person_profile**: case and person (one per subject of a case, since last seen and the
circumstances belong to one disappearance), height, weight, build, hair, eyes, distinguishing
features, medical or risk notes, last seen at (date/time), last seen location, circumstances. A
second case about the same person starts from the description on their latest profile in a case
the user may see. Photos are documents linked to the person. Migration `0052_intake_form.sql` added
the rest of what MCM's intake form asks about the missing person (sex, gender identity, complexion,
race or ethnicity, tribal affiliation, dental, glasses, contact lenses, braces, retainer, tattoos and
piercings, scars and birthmarks, clothing, last seen as told, who with, high-risk activity, missing
before, abuse history, drugs or alcohol, school, associates and their criminal history, photo
available). The same columns are on `inquiry_intake_form`; `MissingPersonDetails` and `DetailsSql`
hold the one list both use. `from_intake` marks a profile an accepted intake made: until
someone saves it, what the form left blank is offered from the earlier case's profile as above.

### Affiliations and the team directory

MCM's own people are ordinary `person` rows, so a client who later volunteers is one record.

**affiliation_type**: admin-maintained lookup list of positions (volunteer, staff, board member,
Family Support Person, ...), with a "team" flag (`is_team`, on by default) marking the types that
put a person in the team directory and protect their client history.

**person_affiliation**: person, affiliation type, from, to, notes (PER-12). Any number per
person, overlapping or in sequence. "Client" is not an affiliation: it is derived from
`inquiry` and `case_participant`.

**skill**: admin-maintained lookup list with a name, definition and retired flag (TEAM-4).

**person_skill**: person, skill, note. (TEAM-4 to TEAM-6)

The **team directory** (TEAM-1) is a query: people with a current affiliation of a "team" type,
returning only directory fields (name, current contact methods not marked unsafe, current
team positions, languages with whether they interpret, skills). It never joins to inquiries,
cases or anything else about the person as a client (TEAM-3). Every role may search it; each
search is access-logged with the people returned. Positions and skills are changed only by
Directors, and never on their own record, checked in SQL (`TeamDal`). The
conflict-of-interest check (TEAM-7) runs when a Director chooses whom to assign: it looks for the
candidate's person among the case's participants and their `person_relationship` rows (built in
stage 11a), and warns without blocking.

**training_type**: admin-maintained lookup list of trainings and certifications: name,
definition, kind (training or certification), default validity in months (optional), retired
(TEAM-13).

**person_training**: person, training type, completed at, expires at (from the default
validity unless entered), issuer, certificate number, notes; certificate copies are documents
linked to it (TEAM-13, TEAM-14).

**screening_type**: admin-maintained lookup list of background checks run on team members:
name, definition, validity in months (blank until MCM's policy sets it), retired (TEAM-17,
TEAM-19).

**person_screening**: person, screening type, provider, requested at, completed at, status
(pending, cleared, needs review, expired), expires at (calculated from the validity period, or
overridden by a Director with a reason), notes; the result is a document linked to it. Readable
only by Directors; a person's own status (current or due, no details) is the only other view
(TEAM-17, TEAM-18). Separate from `background_finding`, which is about case participants.

**person_reference**: person, referee name, relationship to the person, referee contact details,
received at, checked by, checked at, notes; the letter is a document linked to it. Readable only
by Directors (TEAM-22, TEAM-23).

**person_incident**: person, occurred at, incident type (admin-maintained list), description,
reported by, action taken, follow-up, status (open, resolved), resolved at, member informed or
acknowledged at, case (optional); documents linked to it. Readable only by Directors (TEAM-26,
TEAM-27); no other query joins to it.

**person_milestone**: person, milestone type (admin-maintained list), occurred at, note, recorded
by (TEAM-29).

The **member timeline** (TEAM-28) is a query, not a table: a union of dated rows from
`person_affiliation`, `person_training`, `person_screening`, `person_reference`,
`case_assignment`, `person_incident` and `person_milestone`, filtered by who is looking
(TEAM-30).

In SQL (0013): `incident_type` and `milestone_type` are Administrator lists (seeded with the
requirement's examples). `person_incident` has `informed_on` and `acknowledged_on` as separate
dates, `resolved_on` exactly when resolved, and `case_id` chosen by case number; the case link
shows the entry to nobody else. The application's login has no DELETE on `person_incident`
(TEAM-27), and an edit keeps the earlier text in the change log. Incidents and their files are
read and changed only by Directors, never on their own record, and only for someone who is or
was on the team (`MemberDal`); every view is access-logged against the person's id only, so a Director on the team can't count
their own incidents from the audit search. Files on an
incident are a fourth team-record kind (`team_kind = 'incident'`), Directors only.
`mcm.can_see_milestones` (Directors and the person) guards milestones; Directors record them,
never their own. The timeline (`MemberDal.GetTimelineAsync`) is the full union for a Director
looking at someone else, and positions, trainings (completed and expired, unless renewed by
then) and milestones for the member themselves; anyone else gets nothing. Volunteer hours
(VOL-6) join it with time entries in a later stage.

**time_entry**: person, date, period end (optional, for an entry covering a period), hours, time
type (admin-maintained list), case (optional, only one the person is assigned to), activity
(optional, when created from an activity's duration), note, entered by (VOL-1 to VOL-6).

**position_requirement**: affiliation type (position), training type. The trainings and
certifications a position requires, maintained by Directors (TEAM-16). The compliance report
(TEAM-24) joins each person's current affiliations to these requirements and to their
`person_training` rows; "expiring soon" uses the reminder period of TEAM-15.

In SQL (0011): the newest record of each training a person holds is the one that counts, so a
renewal is a new row and the earlier one stays as history. `mcm.training_status(expires_on)`
gives current, expiring (within `mcm.training_reminder_days()`, the Administrator's
`training_reminder_days` setting, 30 by default) or expired, judged by `mcm.local_today()` (the
date in Minnesota); a required training with no record is missing. A person is in compliance
when every requirement of every position they hold today is current or expiring.
`mcm.can_see_training_details(user, person)` (Directors and the person) guards the details;
the directory shows only the names of current ones. Changes are made by Directors, never on
their own record (`TrainingDal`). The report and its CSV export (Export permission, ADM-3) are
access-logged. Until alerts and content-free emails arrive (stages 9 and 10), expiring and
expired certifications are listed on My work: everyone's still in a position for Directors, the
user's own for anyone else. Certificate copies are documents linked to a `person_training`
(see "Files on team records" below).

In SQL (0012): `screening_type` also has `required` (every team member is expected to have it;
none is marked until MCM decides). The screening of each type that counts is the latest by
completion date (or, while not done, request date), so a redo in progress counts over an
older one and the older one stays as history. `mcm.screening_standing(status, expires_on)`
gives pending, needs review or expired from the status, and otherwise current, expiring or
expired from the expiry date as for trainings. A Director's expiry other than the type's
standard (completion date plus validity; any expiry on a type without one) needs a reason
(TEAM-19), checked in the business layer. Screenings and references are read and changed only
by Directors, never on their own record, and only for team members (`ScreeningDal`); the person's own view is "current" or
"due" per screening type, nothing more (TEAM-18). The screening overview (TEAM-20) lists
everyone holding a team position today (the reading Director excluded), with their latest
screening of each type, a "missing" row for each required type they lack (or one row if they
have no screening at all), and their reference count against the `expected_references`
setting (2 by default, TEAM-23); it is access-logged. Expiring and expired screenings appear
on Directors' My work with the certifications. `reference.checked_by` is whoever first
recorded the check date. Warnings when assigning someone to a case (TEAM-21, TEAM-25) come with
case assignment.

**Protected people** (TEAM-8 to TEAM-12): a person is protected if they have any
`person_affiliation` of a "team" type, current or past. This is computed from affiliations, not
stored as a flag, so it can't be forgotten. The access filter used by every query that returns
inquiries (tips included), case participation or background findings adds two conditions for users who
aren't Directors:

- a record involving a protected person (as inquiry caller or subject, including a tip's
  caller, case participant or finding subject) is returned only if the user is assigned to that case, or, for an
  inquiry, recorded it (TEAM-10);
- a record in which the user's own person takes part is returned only if a Director has
  assigned the user to that case (TEAM-11).

Person search and the caller-history screen return directory fields only for protected people
(TEAM-9). Tests cover each of these paths, as for case-level access (SEC-2).

In SQL (0010): `mcm.is_team_person(person)` is the protection test.
`mcm.can_see_client_data(user, person)` is true for the intake team, case workers and Directors,
except for a protected person (Directors only) and the user's own person
(`app_user.person_id`, nobody). `can_edit_person`, the person branches of `can_see_link` and
`can_see_task`, and a person's History use it. `mcm.inquiry_hidden_from(user, inquiry)` hides an
inquiry whose caller or help-request subject is the user's own person, or is protected unless the
user is a Director or recorded the inquiry; `can_see_inquiry` applies it. The user who does a
task on a person keeps it when the person becomes protected. Protection is never lifted by an
edit: a team position someone has held can't be unticked as "team" (trigger
`affiliation_type_keep_team`), and a Director ends a person's team position rather than
removing or retyping their only one (`TeamDal`). The case parts
(participants, findings, assignment by a Director) follow when those tables arrive.

#### Volunteer hours

| Table | Columns | Notes |
|---|---|---|
| `time_type` | lookup columns | VOL-1: case work, intake and phones, training, events and outreach, administration, board; the Administrator keeps the list |
| `time_entry` | person_id, worked_on, period_end, hours, time_type_id, case_id, activity_id (unique), note, entered_by | VOL-1, VOL-3: a day, or a period when period_end is set (after worked_on); hours above 0 and at most 24 for each day (`time_entry_fits`), never over 1000; note up to 1000 |

Entries belong to a person, not a user, so a Director can enter hours for a team member with no
account (VOL-5). `mcm.can_see_time(user, person)` is true for Directors and for the user's own
person (`app_user.person_id`); listing, reading and changing an entry all use it, and a Director
enters hours only for a team person (`mcm.is_team_person`). Trigger `time_entry_case_check` keeps
the case one the person's account is or was assigned to, and the activity one that account
recorded; a person merge skips it. An activity with a duration is offered once to the user who
recorded it (VOL-4): `activity_id` is unique, and the offer is capped at a day's 24 hours.
Viewing hours writes `time_entry` to the access log with the person's ID.

The hours report (VOL-6, `TimeDal.GetReportAsync`) totals hours by person and by kind of time for
entries that start in the period, for Directors only since it names people; it is logged as a
report (or an export) with the IDs of the people in it. The `volunteer_hour_value` setting (0037,
empty or dollars above 0 and at most 1000) adds the value of the hours at that rate. A person's
timeline shows one line per calendar year with that year's hours, to the person and to
Directors (`mcm.can_see_time`).

### Inquiries and intakes

Built in stage 3 (migration `0005_inquiries.sql`): `inquiry_type`, `inquiry`,
`inquiry_status_history`, `inquiry_help_request` and `inquiry_tip`. Not yet: `tip_case` and
source protection (stage 9), `intake` (stage 4), the police agency as an `organization` (stored
as text for now). Closing is on the inquiry itself (status, closed at, history) rather than
on `inquiry_help_request`, and only the description and the last contact carry an information
source so far. Inquiry numbers are given out under a transaction-level
advisory lock as one more than that day's highest number, instead of a `number_sequence`
table; cases can move to the same scheme or the table when stage 4 builds
the intake.

**inquiry_status_history** (INQ-8): inquiry, from status, to status, reason, changed at, changed
by. A row is written when an inquiry is first saved and on every close or reopen.

**inquiry**: every incoming contact, whatever its type (INQ-1 to INQ-3). Main tab columns: id,
number, received at (the only required column, defaulting to now), channel, inquiry type
(admin-maintained list; "not yet classified" by default), first recorded as (the type it was
first saved with), recorded at (when it was first saved; starts the 48-hour intake window for a
tip, TIP-12), caller name and caller phone as given (text), caller person (optional link
to a `person`, can be added later), about name and about age or date of birth as given (text,
INQ-1; matched against case subjects, INQ-11), police agency (optional `organization`) and police
case number as given (text; matched against law-enforcement `external_reference` numbers after
removing spaces, dashes and case, INQ-11), description (the intake member's prose), recorded by,
related inquiry (INQ-9), back-entered. The caller's name and phone stay as given even when a
person is linked, so the record shows what the caller said.

Type-specific details live in one-to-one detail tables, one per detail tab, so the main table
stays simple and a tab's details survive a change of type:

- **inquiry_help_request** (INQ-4 to INQ-6): subject person, last confirmed contact with the
  subject, evidence status, triage priority, assigned intake
  team member, disposition, closed at, information sources.
- **inquiry_tip** (TIP-1 to TIP-10): when the caller got the information (date/time, an
  approximate flag, and free text such as "about three weeks ago"), where (free-text location),
  source protected (yes/no), verification status (unverified by default; corroborated,
  verified, discounted, could not be verified), follow-up owner. The cases it is attached to are
  rows in `tip_case`.
- **inquiry_intake_form** and **inquiry_intake_contact** (INQ-13, built in migration
  `0052_intake_form.sql`): MCM's intake form, one per inquiry, and its additional permitted
  contacts. Text as the caller gives it, all optional; the age, police agency and police case number
  stay on `inquiry`. The type with code `intake` shows the tab. The data layer refuses changes once
  the intake is accepted, and refuses a requester while the inquiry's source is protected (TIP-2); protecting the
  source after acceptance clears the requester, and the inquiry's history hides them like the caller.
- **tip_case** (TIP-5, TIP-8, TIP-13; built in stage 9): tip (inquiry), case, attached by, attached at. One row
  per case; detaching deletes the row, and the change log keeps the history. A tip with no rows
  is unattached. Who may attach or detach is `mcm.can_attach_tip`; attaching alerts the case's
  assigned case workers and every Director not taking part in it (alert kind `new_tip`, linked to the tip) and gives the
  lead a task to review it (TIP-6). The content-free email comes with the other reminders in stage 10.

**intake**: inquiry, assessed by, assessed at, assessment, decision (accept, decline, refer), decision reason, recorded by. MCM's
intake team decides together, so there is no separate approval step. The model allows more
than one intake per inquiry; policy can limit it to one.

Built in stage 8a (migration `0016_intakes_cases.sql`): `intake` (inquiry, assessed at, decision,
reason, assessment, referred to, case, recorded by). Only intakes and help requests get a decision (INQ-6),
and only the intake team records one (a case worker or Director inherits that role). Accepting
opens the case in the same transaction; a check ties an accept to its case and a refer to the
organization it was referred to, and a partial unique index allows one accept per inquiry, so an
inquiry opens at most one case. Decline and refer can be recorded again later. The structured
fields of MCM's paper form are the inquiry's `inquiry_intake_form`, since they are gathered before
the decision, over one call or several.

Accepting an intake with a form (INQ-13) puts it all on the case in the same transaction. The missing
person, the requester (reporting party) and each permitted contact are a new `person` or the one the
intake member chose; someone who looks like a person already on record must be chosen or ruled out
first (PER-5), and so must someone named twice on the form. A chosen person's record is only filled in where it is empty, and given contact
methods it doesn't have, marked "safety unknown". The rest goes to `missing_person_profile`,
`person_vehicle` and `external_reference` (police, NCIC, NCMEC; the officer, address and other
jurisdictions are the police reference's notes). If the form's people changed after the decision
page was opened, the save is refused as out of date.

### Cases

**case**: id, number, intake, opening category, current category, closing category, status,
missing since, reported at, opened at, located at, closed at, closure reason, back-entered.

Case number (CASE-2): `YY-MMDD-NN`, unique, never updated. The date part is `opened_at` (the
day the intake is done and the case opened) in MCM's time zone (America/Chicago); `NN` is the
next sequence for that date, at least two digits. Inquiry numbers (INQ-1) work the same way
with an `I-` prefix and their own sequence, dated by `received_at` when the inquiry is first
saved; correcting `received_at` later doesn't renumber it. A `number_sequence` table (kind:
case or inquiry, date, last sequence) is locked and incremented in the same transaction that
inserts the row, so concurrent saves can't collide; a unique index on
`case.number` and `inquiry.number` backs it up. A back-entered case (HIST-1) stores its paper number as given,
checked against the format and the unique index, and bumps that day's sequence if needed so
later numbers don't reuse it. Sorting by number sorts by opening date only within a century,
so lists sort by `opened_at`.

Built in stage 8a (migration `0016_intakes_cases.sql`): `case_file` gained opening, current and
closing category, missing since, reported on and located on (dates) and closure reason; a
trigger refuses any change to the number or the opening category (CASE-12), and a check keeps
the closing category set exactly when the case is closed. Case numbers use the same scheme as
inquiry numbers (one more than that day's highest, under a transaction-level advisory lock)
rather than a `number_sequence` table. `case_assignment` gained `assigned_by`.
**case_status_history** (case, from status, to status, reason, changed at, changed by) gets a
row when the case opens and on every close or reopen (stage 8c). Only case workers
(and Directors) can be assigned. The first case worker assigned or given edit access on an open
case with no lead becomes the lead; removing the lead
while others remain needs a new lead in the same step, and the lead can't be made read only
(CASE-26). Directors see assignment warnings (no screening on record, an expired screening,
out of compliance on required training: TEAM-21, TEAM-25) but they never block an assignment.

Adult or minor (CASE-18) is not stored on the case: it is worked out for each subject from
`person.date_of_birth` (or approximate birth year) and `case.missing_since`. A subject's
`case_participant` row has an optional manual override (adult/minor, reason, set by, set at)
for when neither is known.

Built in stage 8b (migration `0017_case_participants.sql`): `case_participant` (one row per person
and role; removing a participant deletes the row, and the change log keeps it), `missing_person_profile`
and `external_reference` (with a generated `match_key`: the number in lower case without spaces or
dashes, for INQ-11). Accepting an intake adds the help request's subject as the subject, a linked
caller as the reporting party, the police case number as the law-enforcement reference, and the
intake form (see "Inquiries and intakes"). Adult or
minor is worked out as of `missing_since`, or the day the case opened when that isn't known; with
only a birth year, someone born 18 years before that day can't be told and is set by hand. A
hand-set value is kept only while the age can't be worked out. `mcm.can_see_case` and
`mcm.can_edit_case` now leave out a participant's own case unless they are assigned to it, Directors
included (TEAM-11), and a Director who takes part in a case never manages its assignments; the assignment list warns when a candidate takes part in the case, or has a recorded relationship
with someone who does (TEAM-7, PER-7). A person's page lists the cases they are
part of that the user may see and counts the others ("linked to 1 other case; ask a Director",
HOME-3); for MCM's own people and the user's own record it shows nothing. The profile is one per case
and subject and follows the case's access (TEAM-8 lets those assigned see a team member's case);
its changes show in the case's History panel. Adding a participant needs the user to see the
person's client side; adding someone who uses the app needs a Director, and is refused if it would
leave no Director who can see the case (TEAM-11). A participation that has ended still counts for
TEAM-11.

**publicity** (built in 0020): case, type (**publicity_type**, admin list: poster or flyer, alert, social media post, press
release, shared public information, other; each can name a `consent_service`, and
`is_public_information` marks the type that keeps a source), where it ran, started on, ended on
(set when it is taken down), approved by, approved at (a Director who may manage the case),
source (for shared public information: link or copy), notes, recorded by. Never deleted. Copies
are documents on it through the record-file columns (`team_kind` 'publicity', seen with the
case) (CASE-19, CASE-29). A different type clears the approval.

**consent_service** (CASE-27, built in 0019): admin-maintained list, seeded with search assistance,
flyers and posters, alerts, and social media. Activity types (`consent_service_id`; a "Search
assistance" activity type is seeded with it) and publicity types each have an
optional link to one of these services. Approving or completing a `publicity` row, or saving
an `activity`, whose type names a service checks in the data layer for a current
(`withdrawn_at` empty) `consent` on the case whose `consent_covered_service` rows include that service (an activity
changed to such a type is checked too; one on an inquiry is refused)
(CASE-28). For an adult subject (CASE-18) the consent also needs a legal authority
(conservatorship, power of attorney, guardianship, court order or other), at least one linked
legal document, and `verified_by` set (CASE-20).

Take-down tasks (CASE-30, built in 0020): withdrawing a consent, or closing the case, creates in the same
transaction a `task` for the lead contact (the user when there is none) for each `publicity` row
with no `ended_on` whose type needs consent for a service no longer covered (every running record on
closing), linked to the case and naming the publicity in `task.publicity_id`, plus one to stop
each service that activity types belong to (search assistance, `task.stop_service_id`, never two open at once): on withdrawal each one the form
covered that no other current form does, on closing each one activities were recorded under.
The same happens when a form is edited to cover less, or stops counting because a case date, a
birth date or a hand-set age group changes who is an adult. A publicity row with an open take-down
task gets no second one. Completing such a task (open to done, by someone who may change the case) sets the
publicity row's `ended_on`; ending the publicity by hand completes its open take-down task.
"Shared public information" names no service, so it needs no consent.

**case_category** and **tag**: admin-maintained lookup lists with a name, a definition shown
to users (CASE-22) and a retired flag (CASE-17); `tag` also has search keywords (CASE-25). Redundancy
warnings (ADM-4) compare a normalized name (lower case, punctuation and extra spaces removed)
for exact matches and use `pg_trgm` similarity for near matches, across names and keywords of
all tags, active and retired. `tag` has an optional parent tag, forming a
hierarchy at most three levels deep (enforced when tags are created or moved), for example
"Vulnerable" → "Medical" → "ADHD". Reports roll every tag up into its ancestors, counting each
case once per tag (RPT-6).

Built in stage 5 (migration `0008_lookups_tags.sql`): `case_category` (with a generic starting
list the Administrator replaces) and `tag` (parent, name, definition, `keywords text[]`, sort
order, retired). A trigger enforces the three levels and refuses a move under the tag's own
sub-tags; names are unique among siblings only. `mcm.normalize_name`, `mcm.name_stem` (drops a
plural ending) and `mcm.tag_redundancy` compute the ADM-4 warnings. `inquiry_type` and
`activity_type` gained a `definition` column. Tags list most-used first once `case_tag` exists
(stage 8); until then they are listed by sort order and name.

**case_category_change**: case, from category, to category, reason, changed by, changed at
(CASE-14). The opening category is never updated after the case is created.

**case_tag**: case, tag, added at, added by, removed at, removed by (CASE-15, CASE-16). Removing a tag fills in the removal columns instead of deleting the
row, so the row is the tag's history; adding it again later creates a new row.

**case_assignment**: case, user, access (edit or read-only), lead (yes/no), assigned by,
assigned at, ended at. Decides who can see the case (CASE-8). A partial unique index allows at
most one current lead per case; the business layer requires one on every open case with at
least one assignment, and requires the lead to have edit access (CASE-26). Lead changes are
updates to these rows, so the change log keeps their history.

**case_closure_request**: case, requested by, requested at, reason, decision (approved,
declined), decided by, decided at. Used while the closure-approval setting is on (CASE-7).

Built in stage 8c (migration `0018_case_categories_tags_closure.sql`): `case_category_change`,
`case_tag` and `case_closure_request` (with the closing category and a decision note; one waiting
request per case). Every closure has a request row: while the `closure_needs_approval` setting
is off, or when a Director who may manage the case closes it, the row is approved at once. A
waiting request alerts the Directors (`closure_request`, linked to the case). The request's tag
checklist (CASE-23) removes the unticked tags when the request is made, and tags change only
while the case is open. Once a request is decided, the Directors' alerts about it are marked
read. A closure that needs no approval replaces a request still waiting from before (declined
as "Replaced by a later closure"). Reopening needs a reason
and is done by a Director or by a member of the intake team with edit access to the case (case
workers hold the intake role; an intake-only member can't reach a closed case until the case
lookup of stage 9). Reopening clears the closing category and reason; the status history and the
request rows keep them. Tag browsing lists the most-used tags first (cases carrying the tag or
one under it now).

**case_participant**: case, person, role on the case (subject, reporting party,
parent/guardian, relative, friend, law-enforcement contact, other), from/to dates, notes, tip
contact (yes/no; defaults to yes for the law-enforcement contact role, CASE-31; only the case's lead
contact or a Director may set it otherwise, and a tip contact is law enforcement or a professional).
This is MCM's "Contact-Case Role" table. Following CiviCase's lesson, a role on a case lives
here, while a standing relationship between people lives in `person_relationship`.

**background_finding** (built in 0027): case participant (so it belongs to one person in one
case), the participation's case (set by a trigger; a finding never moves to another
participation), source, record type (criminal case, arrest, warrant, protection order, registry
entry, other), jurisdiction, record number, record date, offense or description, disposition or
status, matched on (one or more of name, date of birth, address, photo, other), match confidence
(confirmed, likely, possible; anything short of confirmed is shown as a possible match, BGC-2),
checked by (the user who did the check, an active case worker or Director, by default whoever
records it), checked on, notes. Seen by whoever sees the case and
changed by whoever may change it (mcm.can_see_finding, mcm.can_edit_finding); no query
outside the case reads this table (BGC-1 to BGC-6). Findings are corrected, never deleted, and a
participant with findings can't be taken off the case. Copies of the records found are files with
`team_kind` 'finding', seen with the case like a consent form's (BGC-4); their label names the
case, not the person. The case timeline lists each finding on its checked-on date.

**external_reference**: case, kind (law-enforcement report, NCIC, NCMEC, NamUs, other), agency,
reference number, notes.

### Work on inquiries and cases

Built in stage 3: `activity_type` and `activity` (on inquiries; on cases from stage 8).
Participants are free text for now. Stage 9a adds the case screen (activities on a case, including the types that need signed consent, CASE-28) and the interpreter (ACT-4): `interpreter_used`, `interpreter_language_id`, and either `interpreter_person_id` (someone on MCM's team) or `interpreter_name` (an outside interpreter). The application's
login has no DELETE right on `activity` (ACT-3): a correction is an update, and the change log
keeps the earlier text. Visibility follows the activity's inquiry or case (`mcm.can_see_activity`).

**activity**: inquiry (of any type) or case (exactly one), type, occurred at, duration, participants
(people and/or users), narrative, next steps, information source, interpreter used (language,
team member or outside interpreter). For type "passed to agency" (TIP-3; the
`activity_type` with `code = 'passed_to_agency'`, a code the application relies on while the
Administrator may rename the type): `agency_organization_id` (required), `agency_person_id` (optional:
someone currently connected to it, PRO-1), `agency_method` (phone, email, online form, in person),
`agency_reference`. A trigger allows these columns only on that type, and requires the agency
there. The tip's activity list names the agency (TIP-11), and the person spoken to counts as a
professional contact (PRO-2).

**referral** (built in stage 9): case or inquiry (exactly one), organization, contact person
(optional: someone connected to the organization, PRO-2), referred on (a date), reason, status
(sent, accepted, declined, completed), outcome, recorded by. Seen and changed with its case or
inquiry (`mcm.can_see_referral`, `mcm.can_edit_referral`); never deleted. Every status change
is kept in **referral_status_history** (from, to, note, who, when). A follow-up task (REF-2) is
a task on the referral's case or inquiry with `task.referral_id` set; a trigger keeps the two
in step.

A professional's record counts their contacts (PRO-2, PRO-4) from what is recorded, over what
the reader may see: the cases they take part in (`case_participant`), the referrals they were the
contact for, and the activities they interpreted at, with the first and last dates.

Access to tips (TIP-5 to TIP-8, TIP-12): an inquiry of the tip type is visible to Directors
always; to the intake team while `now() < inquiry.recorded_at + intake window` (a setting,
default 48 hours); and after that, if it has no `tip_case` rows, to every user with the case worker
role, or otherwise to the assigned case workers of any of its cases (case content). Case workers
also have every intake team right, so they are included in the window. No one, a Director
included, sees a tip attached to a case they take part in unless assigned to it (TEAM-11), and an attached tip stays a tip
(its type can't change until it is detached). For a tip with
`inquiry_tip.source_protected` set, the caller columns (caller name, caller phone, caller person)
are returned only to Directors, the intake team within the window, and after it to case workers
with an **edit** assignment on any of the tip's cases (or every case worker while the tip has
no case) (TIP-2); everyone else gets them
as null with a "protected source" marker, and every query that goes from a person to their
inquiries (caller history, person search, PEP shared file, professional contact report) leaves
the tip out for them. The rule is a CSLA authorization rule on those properties backed by the
same filter in the data layer, so no screen can show the caller by mistake. The intake team attaches
tips to any case through the limited case lookup (CASE-11), which reads only case number,
subject names (matched on `person` names and other names with `pg_trgm` similarity, the same
matching as person search; INQ-11 runs it automatically from an inquiry's "about" name or police case
number, which is matched against law-enforcement `external_reference` numbers), open/closed, assigned case workers and tip contacts (for `case_participant` rows
with `tip_contact` set: the person's name, `person_organization` and work contact methods only,
never the role, dates or notes of the participation; a case whose subject is a protected person
returns only a "contact a Director" row with no number or names); that query is the only one that returns
cases a user isn't assigned to. Attaching and detaching are inserts and deletes on `tip_case`, so the change
log records them. Inserting a second `tip_case` row for cases that aren't related adds the pair
to the possible-connections review (TIP-13, LINK-3).

**task** (built in stage 4: linked to a person, inquiry or case; the publicity link came in stage 8 and the referral link in stage 9, each alongside the case or inquiry): title, owner, due at, priority, status, linked record (person, inquiry, case,
referral or publicity), completed at, completed by, completion note. A task linked to a case is
visible only to those who can see the case.

**case_task_template** (CASE-10, built in `0042_case_task_templates.sql`): a lookup list the
Administrator keeps (name, definition, sort order, retired) with `event` (opened, closed or
reopened), `due_days` (0 to 365, or none) and `priority`. Each active template becomes a task on
the case in the same transaction as the change, its name the title and its definition the notes,
with `task.template_id` naming the template. Closing and reopening tasks go to the lead contact
(the user making the change when there is none), due counting from that day. Nobody is assigned
when a case opens, so opening tasks are made when the case gets its first edit assignment (which
is always the lead, CASE-26, whether assigned with edit access or given it later), for that case
worker, due counting from the day the case opened but never before today (an edit assignment made
while the case is closed counts as the first, so that case gets none); a
case gets each template's opening task once, and a case back-entered from paper (HIST-1) none. The list starts with "48-hour check-in" (high
priority, due 2 days after opening), which the Administrator can change or retire.

**alert** (built in stage 7 with the kinds `access_change`, for Directors, ADM-10, and
`second_factor_reset`, for Directors, ADM-10, and `access_lockout` and `second_factor_lockout`,
for Administrators, ADM-6 and SEC-1; later stages add kinds and the emails): user, kind
(for example new tip), linked record, raised at, read at, emailed at.
Carries no text of its own; the screen builds the message from the linked record, checking
that the user may still see it (HOME-4, TIP-6). `mcm.raise_alert(role, kind, record type, record id)`
raises one for every active user holding the role.

Built in stage 9a: `organization`, `professional_type`, `person_organization` and `professional_note`, with `contact_method.person_organization_id` marking a work contact (a trigger keeps it to the same person's connections). Organizations are the Administrator's (retired, never deleted); connections change with the person (`can_edit_person`); a note changes by its author or a Director (never on one's own record). Reading needs the intake role. Connections and notes are
work information, so they show for a protected person too (TEAM-8); their non-work contact details and anything about them as a
client follow the person rules (PRO-7), and the directory shows a protected person's work phones and emails only (TEAM-9).

**organization**: name, kind (law enforcement agency, county CPS, social services, law firm,
legal aid organization, news outlet, advocacy organization, partner nonprofit, school, other),
contact details, notes, retired.

**person_organization**: person, organization, title, professional type (admin-maintained
list: officer, detective, CPS worker, social worker, attorney, journalist, advocate, other),
from, to (PRO-1). The professional contact report (PRO-3, built in stage 10d as
`ProfessionalReportDal`, `/reports/professionals`, Directors only) counts a professional's contacts
as PRO-2 does on their page: the cases they take part in (once each, from the day they joined),
the referrals they were the contact for, and the activities they interpreted at or a tip was passed
to them in. An organization's contacts are the referrals to it, the tips passed to it, and the cases
its people took part in while connected to it (`from`/`to`). Each line has the contacts, distinct
cases, first and last dates and the case numbers; totals by professional type and organization
kind; filters by period, type, kind and organization (a type also narrows the organizations' lines
to their people of that type). Only what the Director may see counts
(`can_see_case`, `can_see_referral`, `can_see_activity`). Each run is logged as a report against
every person, organization and case it names.

**professional_note**: person, text, written by, written at, edited at (PRO-6).

The **professional directory** (PRO-5) is a query over people with any `person_organization`
row. It returns only the person's name, their `person_organization` rows, contact methods with
an organization connection, and `professional_note` rows; it never joins `case_participant`,
`activity` or any other case table, so it can't leak a case the user can't see (PRO-7). Opening
the full person record still goes through the normal person and case access filter. Directory
views are access-logged like any person view.

### Connections between cases

**person_vehicle** (built in 0028; year in 0052): person, year, make, model, color, plate, plate state, notes (LINK-1);
at least one of make, model or plate. A stored plate match value (letters and digits, upper case) is
used by the match check. Client data: seen with `mcm.can_see_client_data` and changed with
`mcm.can_edit_person`, like the person's other names.

**match_candidate** (built in 0029): person A, person B (each pair once, A < B), score, name
similarity, matched on (the identifiers that matched besides the name), first found at, last
found at (when something new last matched), status (open, same person, related cases, not the
same person), decided by, decided at, note (LINK-2, LINK-3). A "not the same person" pair is
raised again only if a new identifier matches; an unchanged pair isn't touched by later checks.
Never deleted by the app.

**related_case** (built in 0028): case A, case B (each pair stored once, A < B), reason, linked by,
linked at, unlinked by, unlinked at, unlink note (LINK-4). Only a Director who can see both cases links
or unlinks; a link is never changed or deleted, only unlinked, and a pair can be linked again. Whoever
can see either case sees the other's number, open or closed, and lead, never its contents (LINK-5);
showing them is logged as a case lookup. Only Directors see the reason. Linking alerts each case's
current assignees (alert kind `related_case`, linked to their own case).

Matching (LINK-2) is deterministic SQL (`mcm.match_people`): another record sharing at least
one identifier (phone digits, email, address or social account after normalization, plate,
date of birth, or a birth year within one when either age is approximate) whose name or other
name is similar (`pg_trgm` similarity 0.6 or more), or somewhat similar (0.45 or more) when a
strong identifier (phone, email, plate, date of birth) matches. Pairs already on a case or an
inquiry together are left out, and a waiting pair drops out of the review once they are (that
record's team sees both; PER-5 covers duplicates). Triggers run
`mcm.check_person_matches` in the same transaction whenever a person's names, birth date,
other names, contact methods or plates change, or they are added to a case or an inquiry, so
the Directors' alert (kind `possible_match`) is immediate; nobody else is told (LINK-2), and a
Director who is one of the two people is neither alerted nor shown the pair (LINK-6). A nightly
run (2:30 AM Minnesota time, as the system) repeats the check over every person, one person per
transaction. Its only
output is `match_candidate` rows and alerts. The Directors' **Possible connections** page
shows each pair, their cases (number, status, category, lead, role) and what matched; deciding
"related cases" links one case of each person (LINK-4). The match functions run with JIT
compilation off: the planner otherwise compiles them at a cost far above the query's.

**person_merge** (built in 0030): kept person, merged person (once), reason, the possible
connection it settled (if any), merged by, merged at (PER-6). Never changed or deleted. A Director
who can see both records in full, with every case and inquiry they are on, neither their own
(`mcm.can_merge_person`), merges them from the **Merge records** page
(from the person's page or a possible connection); `mcm.merge_people` does it in one transaction:
every foreign key that points at `person` (found from the catalog, so later tables are covered)
moves to the kept record (work contact details after their organization connections), after
duplicates of the kept record's own rows (language, skill, the same part on the same case, the same
file link) are folded into it (flags combined, missing values filled, notes appended) and removed. The merged name becomes an "other" name of
the kept record; a missing birth date, gender or interpreter flag is filled from the merged record
and its notes are appended. The merged record stays with `merged_into` set, out of search and
lists, and an old link to its page leads to the kept record. Refused when both records belong to app
users, both have a missing-person profile on the same case, or the merged one has background
findings on a case part the kept one also has. The pair's possible connection is marked "same
person" whatever was decided before; its alerts, and those of the merged record's other waiting
pairs, are read; and the kept record is checked again for matches, which raises those pairs again
against it where they still match. The kept record's
history includes the merged record's.

### Previously encountered persons (PEPs)

**pep** (built in 0031): person, designated by, designated at, reason, closed by, closed at,
close reason (PEP-1). At most one open designation per person; a closed one stays and a person can
be designated again. Directors (who see the person in full, never their own record) designate and
close; only Directors see the reasons. A merge (PER-6) moves a designation to the kept record and
closes it if the kept record is already designated.

**pep_request** (built in 0031): person, case, note, requested by, requested at (PEP-1). Anyone
who can see a case the person is on asks; the request is an alert (kind `pep_request`) to the
Directors. Never changed or deleted.

**pep_link** (built in 0031): person, case or inquiry, linked at (PEP-5). Written by triggers on
`case_participant`, `inquiry` (caller), `inquiry_help_request` (subject) and `tip_case` when
the person has an open designation; the alerts (kind `pep_linked`) point at it, and the case
numbers they name are read when shown, for users who may see the file. The case's lead and
assigned workers, the Directors, and the leads of the person's other open cases are told; a link
only a protected tip source makes (TIP-2) is told to the Directors alone (and alerts about a caller
are settled for everyone else when the tip's source is protected later), and nobody is told about
their own record. The inquiry check runs at commit, when the tip's details are saved too. Someone
assigned to a case later is told about the PEPs already on it. A merge (PER-6) where one record
is a PEP tells about each link the other record brings that is new to the PEP, once, instead of
row by row. Alerts name an inquiry only to whoever may see it, and the case numbers they name
that the user can't open are logged as case lookups.

`mcm.person_links(person)` lists what a person is linked to (PEP-2): cases they take part in,
inquiries they called about or are the subject of, and the cases those tips are attached to,
marking links only a protected source makes. `mcm.can_see_pep_flag` (anyone with a record role
who may see the person, never the person themself: PEP-6, PEP-10) decides who sees the "PEP" badge
in search, duplicate warnings ("possible match with a PEP", PEP-7), the person picker, inquiries
and the person's page; `mcm.can_see_pep_file` (Directors; and, while the designation is open, case
workers assigned to a linked case) decides who opens the file. Each view of the file is access-logged against the person (PEP-9).

**pep_record** (built in 0032): the PEP's person (not one designation, so records stay through a
closed and renewed designation), kind (missing-person incident outside MCM's caseload,
allegation, charge, conviction, protection order, other), date, jurisdiction, record number,
description, legal status for allegations and charges (alleged, charged, convicted, dismissed,
unknown), matched on, match confidence (confirmed, likely, possible), source, recorded by,
recorded at; documents linked to it (PEP-3, PEP-4).

**pep_record_person**: PEP record, person (optional), name as text (for people not in MCM's
records), role in that record (for example sibling, alleged victim). (PEP-3)

**pep_record** also has a visibility (Directors only, or shared with linked cases; default
shared, PEP-14). `mcm.can_see_pep_record`: shared records for whoever may see the file,
Directors-only ones for the Directors; `mcm.can_edit_pep_record`: Directors who may see the file.
An allegation or a charge must have a legal status, and nothing else has one (PEP-4). Records are corrected, never deleted.
Their documents are `document_link` rows with team kind `pep_record`, seen and added with the
record. **pep_record_person** (built in 0032) rows are added and removed one at a time (each person or name once, never the PEP themself; a merge, PER-6, settles anyone it would name twice or on their own record); a person
record is named only to those who may see the person's client data. A Director's history of the
person includes designations and the outside records they may see.

**pep_note** (built in 0033): PEP, title, text, visibility (default Directors only), written by,
written at (PEP-12). Corrected, never deleted. Documents not tied to any case are attached to a
note (`document_link` team kind `pep_note`) and are seen with it. `mcm.can_see_pep_note`: shared
notes for whoever may see the file, Directors-only ones for the Directors; `mcm.can_edit_pep_note`:
Directors who may see the file.

**pep_summary** (built in 0033): PEP, text, visibility (default Directors only); one per PEP;
updated by and at, with every edit in the change log (PEP-13). A merge (PER-6) joins the merged
record's summary onto the kept one's, Directors only if either was, and is refused when the two together would be too long to keep. The history of the file's material (designations, outside records, notes, summary) is for the Directors, since an item shared today may have been Directors only when an earlier version was written. Who may read shared material
(summary and notes) is `mcm.can_see_pep_material`. Someone who may not read the summary isn't told
that there is one.

**pep_highlight** (built in 0034): PEP, item kind and id (their part in a case, a background
finding, an inquiry or tip, an activity, a document: an item of the consolidated file), comment,
marked by, marked at (PEP-13). Directors only. Each item once; unmarking removes the row (the change
log keeps it); a merge keeps an item marked on both records once, with both comments.

The **shared file** (PEP-2, PEP-6) is a query: the person's `case_participant` and `inquiry`
links (any type, including tips) plus shared `pep_record`, `pep_note` and document rows. A
user assigned to any
case linked to the person sees those shared items and, for every linked case, only its number,
category, status and lead (from the same narrow read as the case lookup, CASE-11), never other
case content.

The **consolidated file** (PEP-11, built in 9f3b as `PepConsolidatedDal`) is a Director-only query
over the person (a merge moves every link to the kept record, so records merged into them are
included): their `case_participant` rows, `background_finding` on them, inquiries and tips where
they were the caller or subject, activities where they were the interpreter or agency contact
(activity participants are free text, so not otherwise linked), documents linked to them or to
their findings, aliases, contact methods and `person_vehicle`, plus all PEP items, summary and
highlights, and `person_relationship` rows with people whose client data the Director may see
(the other person is logged too). Each view is
logged against the person, every item and every case and inquiry it draws from. The printable version (PEP-15, stage 10d) is rendered from the same
query on the server (`/people/{id}/pep/print?sections=...`), with the sections the Director chose and
"CONFIDENTIAL" at the top and bottom of every printed page; the browser prints it or saves it as a
PDF, so no PDF library is needed. It needs the Export permission as well (ADM-3) and is logged as an
export naming the sections and the items they print.

The **PEP reports** (PEP-8, stage 10d): the file shows each linked case's opened and closed dates,
and a combined timeline (designations, cases opening, closing and reopening, inquiries, dated
outside records, notes) built only from what the file already shows that user; closings and
reopenings from `case_status_history` only for cases the user may open, the current dates for the rest. The list of PEP files (`/peps`,
`PepDal.ListFilesAsync`) covers every file `mcm.can_see_pep_file` lets the user open, with counts
of linked cases, outside records and inquiries under the same rules as the file; it is logged as
a search naming every person listed.

Alerts (PEP-5) are raised by the business layer whenever a `case_participant` or `inquiry`
row is saved that links a person with an open `pep` designation; the alert
row points at the PEP file, and the app shows the case numbers to recipients
entitled to see them.

### Documents

Built in stage 4 (migration `0007_tasks_documents.sql`): `document`, `document_chunk` and
`document_link` (to a person, inquiry or case; from 0012 also to a team record, below), plus the `max_upload_mb` setting
(DOC-9). Each document has an access classification (standard or sensitive, DOC-1). File types
are decided from the file name; program and script files are refused (DOC-5). A family's KidsIdKit
PDF or export (DOC-6) is an ordinary document. The export (`KidsIdKitExport*.xml`) is encrypted with
the family's PIN, so it is downloaded, never shown, and the upload screen says so when a chosen
file is named like one (only the name is checked; nothing is recorded from it); the app never
decrypts or interprets it (like every upload, it is checked for programs and,
when scanning is on, for malware).

Malware scanning (DOC-5, stage 11, migration `0041_malware_scan.sql`): before a file is stored,
the data layer refuses anything whose first bytes are a program or a script (Windows and Linux
programs, macOS programs, `#!` scripts), whatever its name, and then sends the bytes to ClamAV's
clamd (`IMalwareScanner`, set by `Malware:Host`; deploy/runbooks/malware-scanning.md). A file
with malware is never stored: the upload is refused, and the refusal is written to the access
log as `access-denied` against the record the file was for, with the signature name. When the
scanner doesn't answer, uploads are refused (never stored unchecked). Scanning is optional and
off by default: without a scanner configured, files are stored and marked not scanned (programs
and scripts are still refused).
**document** gains `malware_scan` (`clean` or `not_scanned`) and `malware_scanned_at` (set
exactly when clean); the document page says which. Files stored before 0041 are `not_scanned`.

A document is visible to anyone who can see any one of its links, so adding a link can widen
who sees it. Linking a sensitive document, or one already linked to a case or a
source-protected tip, to another record needs a Director. Beyond that, the classification is
a label for now; any other effect is decided with case-level access in a later stage.

**document**: id, file name, content type, size, SHA-256, description, source, date of
the document, uploaded by, uploaded at.

**File bytes** are stored through an `IDocumentStore` interface (put, open for reading as a
stream, delete), keyed by document id. Everything else about a document (metadata, SHA-256,
links, access rules, audit) stays in the database whatever the store is.

- **First implementation: PostgreSQL.** **document_chunk**: document, sequence, bytes (`bytea`,
  up to 1 MB per row), in its own table, written and read a chunk at a time, so listing
  documents never loads file bytes and a large upload never sits in memory whole. The change
  log records each chunk without its bytes; the application's login can't update or delete
  chunks (DOC-4). One
  backup covers records and files together, a restore brings both back consistent, an upload
  or a destruction is one transaction, and the container needs no file storage of its own
  (MNT-4).
- **Possible later implementation: object storage** (S3-compatible or Azure Blob), if files
  outgrow the database. The bytes move; nothing else in the application changes.
- **Size**: about 40 cases a year at perhaps 25 files of about 2 MB each is roughly 2 GB a
  year, about 20 GB over ten years. Each file is limited to 100 MB by default (DOC-9).
  Revisit the store when total file size passes about 50 GB, or if video uploads become
  common.

**document_link**: document, linked record (person, inquiry, case, background finding,
publicity, consent form, training record, screening, reference, incident or PEP record). A document is
visible to someone who can see at least one record it is linked to.

**Files on team records** (0012): a link to a training, screening or reference is
`team_kind` (training, screening or reference) plus `team_record_id`, checked by a trigger.
`mcm.can_see_team_record` decides who sees it: a training's, Directors and the person
(TEAM-14); a screening's or reference's, Directors only, never their own (TEAM-18, TEAM-22,
TEAM-11).
`mcm.can_edit_team_record` (Directors, never on their own record) decides who adds files and
changes their details. Such a link is the file's only one: it can't be linked elsewhere or
unlinked, so a result or letter is never shown through another record. A training, screening
or reference with files is kept (a delete trigger refuses), since files are never deleted
(DOC-4). Each has a page of its files at `/team-records/{kind}/{id}`.

Destroying records (RET-3, RET-5): a document linked only to records being destroyed is
destroyed with them (metadata, links and bytes); a document still linked to a record that is
kept stays, minus the links to the destroyed records. With the PostgreSQL store this is one
transaction. With an external store the bytes are deleted after the database commits, by a job
that retries until the store confirms the object is gone, including any versions or
soft-deleted copies the store keeps.

### Users, access and audit

**app_user**: id, person (the user's own person record, so their languages, skills and
affiliations are in one place), display name, notice email (where content-free notices go,
TASK-3; set by the Administrator, because a sign-in account's email may be hidden or change),
status (active, disabled), last sign-in. Records refer to users by this id, and departed users
stay so history still shows who did what.

**app_user_role**: user, role (Director, Intake team, Case worker, Administrator, Reporter) or
permission (Download, Export), granted by, granted at. Read on every request (ADM-8): the
server builds the user's claims from these rows, not from the sign-in provider. The change log
records every grant and removal; ADM-10 alerts come from them.

**user_login** (built in stage 7): user, provider (microsoft, google, apple; `development` for the
development sign-in page's stand-in account, which works only on development and test
databases), provider subject (the provider's
permanent account id; unique with provider: Microsoft's is the tenant id and object id together,
which stay the same across app registrations; Google's and Apple's is `sub`), tenant id (Microsoft only: the organization the
account belongs to; MCM's own tenant id skips the app's second factor, SEC-1), email and name as
the provider reported them,
added at, added by, last used (ADM-2, ADM-9). Sign-in looks up provider + subject only.

**access_code**: code hash (SHA-256 of the code without dashes or spaces, upper case; left out of
the change log), made for (name), created by, created at, expires at (the `access_code_days`
setting, default 7), used at, withdrawn at (ADM-6). The code itself is never stored; the request
that used it points to it.

**access_request**: provider, provider subject, email and name as reported, name entered,
access code, requested at, status (pending, approved, declined), decided by, decided at,
resulting user (ADM-5, ADM-7); at most one pending request per account. Failed code attempts are
rows of **access_code_failure** (provider, subject, at), counted per account over the last hour for
the lockout (ADM-6; the fifth alerts the Administrators), and are written to the access log
(`access-code-wrong`), as are requests (`access-request`) and sign-ins by accounts without access
or of disabled users (`sign-in-refused`), for the sign-in history (AUD-10).

**user_credential**: user, kind (passkey, authenticator app), credential id, public key and
signature counter (for a passkey) or protected secret and last time step used (for an
authenticator app; the secret is encrypted with ASP.NET Core data protection and left out of the
change log), name ("phone", "laptop"), created at, last used (SEC-1). A user registers their
first one at their first sign-in after approval, while **app_user.second_factor_setup_open** is
true; a setup, or a sign-in that skipped the step (MCM's Microsoft 365), closes it, and only the
Administrator's reset (which removes them all and alerts the Directors, `second_factor_reset`)
opens it again, so whoever holds one of the user's provider accounts can't add their own.
Wrong authenticator-app codes are rows of **second_factor_failure** (user, at): five in an hour
lock codes out for that user and alert the Administrators (`second_factor_lockout`), and each is
written to the access log (`second-factor-wrong`). The sign-in's access-log detail says how the
second step was given (passkey, authenticator app, or "MCM Microsoft 365" for an account that
skips it). The setting `second_factor_skip_mcm_tenant` (on by default) is SEC-1's exception.

**setting**: name, value (for example `case_closure_requires_director`, session timeout).

**data_protection_key**: ASP.NET Core data-protection keys, kept in the database so the app
can move between hosts or restart without signing everyone out (MNT-4).

**retention_policy** and **legal_hold** (RET-1, RET-2, RET-4, RET-7; migration `0045_retention.sql`):
`retention_policy` has a row per kind of record (`case`, `inquiry`, `tip`, `screening`, `reference`,
`incident`, `training`: years from 1 to 100, action destroy or reduce to statistics) and, for closed
cases, an optional row per closing category that takes the place of the period for all closed
cases. Closed cases are always reduced to statistics (a check constraint). No rows are seeded: until
the Administrator sets a period at `/admin/retention`, a kind of record is kept indefinitely (MCM's
default for closed cases, 20 years, is suggested on the page). `legal_hold` (record kind and id,
reason, placed and released by a Director, one active hold per record) stops destruction.

The view `mcm.retention_record` lists every record with a period set: when its clock started, when
it is due, the action, and what holds it. A closed case counts from the day it last closed, so
reopening stops the clock and closing again starts it over; an open case is never listed. An
inquiry or tip counts from the day it closed, and only while it never became a case and isn't
attached to one (those go with the case). A team member's screening, reference, incident or
training record counts from the later of its own date and the end of the person's last team
position, and is never due while they hold one. Automatic holds are computed, not stored: a case is
held while someone on it is a PEP or a related case (LINK-4) is open; an inquiry while its caller,
the person it is about, or a person linked to it is a PEP. The retention review at `/retention`
(Directors) lists the records past their period, with their holds, and the legal holds in place; a
record the Director can't see (TEAM-11) is counted, not listed. Opening it writes a report entry to
the access log per kind of record, naming the records listed. Reducing cases (RET-2, RET-3, RET-5, RET-8; migration `0047_reduce_cases.sql`): on the review a
Director chooses cases that are due and not held, and confirms. `mcm.reduce_cases(ids)`, a
`SECURITY DEFINER` procedure owned by `mcm_owner` and the only way in for the application login,
checks each case again (Director, can see it, closed (RET-7), due, no automatic or legal hold),
records one `mcm.destruction`, and for each case writes its statistics record and calls
`mcm.destroy_case_records`. That destroys the case and what is only its: the inquiries that go with
it (`mcm.case_inquiries`), their intakes, activities, referrals, tasks and history, participants
on it, profiles, consent forms, publicity, findings, tags, assignments, links, alerts, released
holds; the files linked only to destroyed records, bytes included (RET-5: a file still linked to a
kept record stays, and the review counts those per case); and the people no kept record links to
(`mcm.person_is_kept`), with their own names, languages, contact methods, vehicles, relationships,
duplicates and files. Kept, with the link to the case removed: team members' time entries (their
notes cleared) and incidents, tips or inquiries also linked to another case. Then the change log is
purged. Any refusal undoes the whole batch.

Applying the policy to every kind of record (RET-1, RET-2, RET-3, RET-5, RET-8, RET-9; migration
`0048_apply_retention.sql`): `mcm.apply_retention(ids)` replaces `mcm.reduce_cases` as the one way
in for the application login. The review lets a Director choose any due record that isn't held, of
any kind. Each is checked again (due, not held, visible; a Director's own team records are another
Director's), one `mcm.destruction` is recorded per kind and action before anything changes, and then:
a closed case is reduced to statistics as above; an inquiry or tip that never became a case is
destroyed by `mcm.destroy_inquiry_records` (intakes, activities, referrals, tasks, help request, tip
details, intake form and its contacts, history, links, released holds, files only its, people no kept record links to), after
`mcm.inquiry_statistic_build` has written its counts when its policy says statistics; a team
member's screening, reference letter, incident or training record is destroyed with the files only
its, and the team member stays. Team records have nothing the reports count, so their only action is
destroy (a check on `retention_policy`). The review's "files stay" count comes from
`mcm.retention_files_kept` for every kind.

**case_statistic** and **case_statistic_count** (RET-8, RET-9; migration `0046_case_statistics.sql`):
what remains of a closed case after it is reduced to statistics. `case_statistic` keeps the month it
opened and the month it closed, days open, opening and closing category (the closing category is
the case's outcome; the free-text closure reason is not kept), the subjects' age group as the
statistics report counts it (adult, minor, both, not known, not recorded), whether it was entered
from paper and whether its closure was (HIST-3), and its tags at closure and at any time.
`case_statistic_count` keeps counts by month of what happened on the case and the inquiries that go
with it (`mcm.case_inquiries`: the inquiry it was opened from and tips attached to it, as long as no other case is linked to them):
inquiries by type and channel, intake decisions, activities by type (the services provided),
interpreters by language, referrals by agency and status, and tasks done on time or late. Keys are
list ids or codes; ids are random, so they carry no time. Volunteer hours are not copied: time
entries belong to the team member and are kept (detached from the case) when it is reduced, so the
hours reports keep counting them. No key back to the destroyed case, no case number, no
exact date, place, name or free text. `mcm.case_statistic_build(case)` writes them; only the
destruction procedure may run it (the application login can't write these tables). The statistics
and tag reports count them with live records, a month at a time: a month counts in the period that
holds its first day, so periods that split a month still add up (a period starting mid-month leaves
that month's reduced records to the period before). In the tag report's "any time" mode a reduced
case counts when its months overlap the period. Without paper records (HIST-3), a reduced case's
opening is left out when it was entered from paper, its closure when that was too, and its counts
when they were dated before it was entered; "any time" counts it only from the month it was
entered. The change log keeps which transaction wrote a statistics record, so the destroyed case's
id (its content purged) can be matched to it; the record holds nothing that names anyone.

### Audit

The audit tables live in their own `audit` schema, owned by a database role the application
does not log in as. The application's login has no insert, update or delete rights on them,
only read rights for the audit screens and the insert function for the access log.

Database roles (created by `deploy/db/bootstrap.sql`):

| Role | Logs in | Rights |
|---|---|---|
| `mcm_owner` | yes, for migrations only | owns the database and the `mcm` schema; member of `mcm_audit` |
| `mcm_audit` | no | owns the `audit` schema and its `SECURITY DEFINER` functions |
| `mcm_app` | yes, the running application | insert, update, delete and select on `mcm` tables; select on `audit`; execute `audit.write_access` and `audit.verify_chain`; owns nothing |

The database setting `mcm.environment` (development, test, pilot or production) is set by the
bootstrap. The synthetic data generator and development sign-in refuse to run unless it is
development or test, so they can't touch a pilot or production database by mistake. Managed
servers without a superuser (Azure Database for PostgreSQL) refuse a custom database setting;
there `deploy/db/bootstrap-managed.sql` puts the value in the one-row table
`public.mcm_environment` (owned by `mcm_owner`, read-only for `mcm_app`), which is read only when
the database setting is missing.

Migrations are numbered SQL files embedded in the data project (`Migrations/NNNN_name.sql`),
applied in order by the owner login, each in its own transaction, and recorded with a checksum
in `migration.applied`; a changed migration that was already applied stops startup.

**audit.change_log** (AUD-1): id, at (`clock_timestamp()`), transaction id, table, record id,
operation (insert, update, delete), user (the `app_user` id, or null), database login, request
id, old values and new values (JSON; for updates, only the columns that changed), previous
entry's hash, this entry's hash.

How it's written:

- An `AFTER INSERT OR UPDATE OR DELETE` trigger on every table in the application's schema
  calls one `SECURITY DEFINER` function that writes the entry. Migrations add the trigger to
  every new table, and a test fails if any table lacks it.
- At the start of every transaction the data layer runs `SET LOCAL app.user_id = ...` and
  `SET LOCAL app.request_id = ...`. The trigger reads them, so each change is tied to the
  person and to the user action (request) that made it. A request id is one data-layer session:
  one user action, such as a save or a search, which may span several objects; its access-log
  entry carries the same id. A change made outside the application
  (a migration, a manual fix) has no user id and is recorded under its database login.
- `TRUNCATE` is blocked on application tables, so nothing can be removed without passing
  through the trigger.
- The hash chain (AUD-3): each entry stores a SHA-256 of its own content plus the previous
  entry's hash, written under a lock so entries are chained in order. A verification job walks
  the chain and reports any break.
- File bytes (`document_content`) are not copied into the change log; the entry records the
  document id, size and SHA-256 instead.

**audit.access_log** (AUD-2): id, at, user, request id, session id, action (view, view-file,
download, search, case-lookup, report, export, sign-in, sign-out, session-timeout,
access-denied), record type, record id (or the ids of the records shown, for a search), case id
(the case the record belongs to, if any), detail (for example search criteria, report name, or
browser/device type at sign-in). Written by the application through an insert-only function;
one entry per meaningful action, not per SQL statement. Each entry is written on its own
connection (a keyed `audit` data source) and committed at once, outside the business
transaction, so it stays even when the work it records is rolled back; it carries that
transaction's request id. The change log is the opposite on purpose: its triggers run inside
the business transaction, so it holds exactly the changes that were committed. The two hash
chains are locked separately (migration `0006`).

Reports built on the two logs:

- **Case access report** (AUD-9): access-log entries with the case's id, plus change-log
  entries for the case's rows and rows that belong to it (activities, attached tips, documents,
  tasks, participants, background findings, assignments), merged by time. The change log finds
  a row's case from the row's own case column (`tip_case.case` for a tip, so a tip shows under every case it was ever attached to).
- **Sign-in history** (AUD-10): sign-in, sign-out and session-timeout entries, grouped by
  session id to show session length. `app_user.last_sign_in` is kept for quick display.
- **Access review** (AUD-5, stage 11, `AccessReviewDal`, no schema change; Directors,
  `/reports/access-review`): every user as they are now (status, roles and permissions,
  sign-in accounts by provider, whether a second step is set up, last sign-in, sign-ins in the
  period, open case assignments) with what to look at (disabled but still assigned, no roles,
  no sign-in account, never signed in or not for 90 days, second step not set up), and the
  access changes of the period from the change log (ADM-10): roles, sign-in accounts and second
  steps added or removed, users added, disabled, enabled or their second step reset, with who
  made each change. Case numbers are shown only for cases the Director can see (TEAM-11; the
  rest are counted). Logged as a report, or an export (CSV, Export permission), naming the cases
  listed.

Built in stage 5 (`AuditReportDal`, no schema change):

- **History** (AUD-6) for a person, inquiry, activity, task or file: the change-log entries of
  the record and of the rows that belong to it (aliases, languages, contact methods; status
  history and detail tabs; file links). A child row's parent is found from its insert entry,
  which always holds the whole row. Anyone who can see the record sees its history; ids in
  the values are shown as names only where the reader can see them. Directors also see who
  opened the record.
- **Audit search** (AUD-4) for Directors and the Administrator: both logs by user, record,
  action and date. Change rows list the changed fields' names, never their values, so the
  Administrator (who has no record access) sees no client data there.
- **Access report** (AUD-9) for a person or inquiry, Directors only: both logs for the record,
  its rows, and the activities, tasks and files that hang off it. The case version comes with
  cases (stage 8).
- Opening a history, a who-viewed list, a search or a report writes its own access-log entry.

Why not log reads in the database (for example with pgAudit): the database sees SQL
statements, not "Sam opened case 26-1212-02", and doesn't know which application user is
behind a query; and pgAudit writes statement text, which can contain client data, to the
server log (against SEC-8 and AUD-8).

Expected volume: a few hundred entries a day at most, roughly 100,000 a year. Small enough to
keep for the life of the records (AUD-7).

Destruction (RET-3, AUD-7; migration `0047_reduce_cases.sql`): `audit.purge_destroyed()`, owned
by `mcm_audit` and callable only by `mcm_owner`'s procedures, runs at the end of a destruction
transaction (one that inserted an `mcm.destruction` row). It first verifies both chains and refuses
if either is broken, so a purge never hides tampering. Every entry of every row deleted in the
transaction, and of rows deleted earlier that named one of them (a participant taken off the case,
an old phone number of a destroyed person), keeps its table, row id, operation, time, user and
request, with its old and new values replaced by `{"destroyed": true}`; a field a kept row had
cleared in the transaction (a time entry's note, a link to the destroyed case) is replaced by
"(destroyed)" throughout that row's history; and a search or case lookup that found a destroyed
record keeps only that it happened, not what was typed. The hashes of both chains are then
recomputed from the first entry changed, so `audit.verify_chain` still passes. `mcm.destruction`
records what kind of record was destroyed, how many, when and by whom, with no id or content.

The one exception to "the application can't change the audit schema": the application login may
call `mcm.apply_retention`, a `SECURITY DEFINER` procedure owned by `mcm_owner`, which checks that
the caller is a Director, that each record is past its period, not held and one they may review,
records the destruction and only then calls `audit.purge_destroyed()`. The application has no other route to
`audit.purge_destroyed()` and no rights on the audit tables themselves.

### Reminder emails

Content-free emails (TASK-3, HOME-4, TEAM-15, VOL-7) go to each active user's `notice_email`. A
background check every 15 minutes (`ReminderMailer`, as the system) sends, only between 7 AM and
9 PM Minnesota time:

- **alerts**: when someone has unread alerts not yet emailed (`alert.emailed_at`), raised in the
  last week; at most one email an hour per person;
- **daily**: once a day, when they have open tasks due today or overdue,
  or certifications or screenings to renew (those at most once a week, kind **renewals**). What
  each person has due is read under their own identity through the same data-layer checks as
  their "My work" page;
- **hours**: once a month, on the first (caught up in the first week if the app was down),
  "log your hours" to everyone linked to a person record, only if the Administrator turned it on
  (VOL-7).

Every email says only what kind of thing is waiting and links to the app: no name, case number,
task title or anything from a record. `reminder_log` (user, kind, sent_at; insert-only for the
app) records what was sent so nothing is sent twice. Each person is checked separately, so one
failure doesn't stop the rest; a failed send to an address is tried again after an hour. A
PostgreSQL advisory lock keeps two copies of the app (during an upgrade) from checking at once. The settings `mail_alerts` and
`mail_task_reminders` (on) and `mail_hours_reminder` (off) turn each kind on or off. Mail is off
while the deployment has no mail server (`Mail__Host` and `Mail__From`); Microsoft 365 sends with
OAuth (`deploy/runbooks/mail.md`).

### Full export

The full export (ADM-3, stage 10e) is a zip that `GET /admin/export/full` streams, never written to
the server's disk: every table of the `mcm` and `audit` schemas the application may read as
`data/schema.table.csv` (PostgreSQL's COPY, CSV with a header), `data/_columns.csv` describing
the columns, every stored file as `files/<document id>/<file name>`, and a README. It is read in
one repeatable-read snapshot (`DbSessionFactory.BeginSnapshotAsync`). Left out on purpose:
`data_protection_key`, `user_credential`, `access_code` (secrets of no use elsewhere) and
`document_chunk` (the files are exported as files); a table the application can't read fails the
export instead of leaving a hole. Only a Director with the Export permission may make one,
checked in SQL (`FullExportDal`). It may include records the app otherwise hides from that
Director (their own person record, a case they take part in, their own team records: TEAM-11);
that is allowed (decided 2026-12-14). A Director with a PEP file or PEP request about them, now
or ever (found in the change log, for every person the account is or ever was linked to), is refused with a message that doesn't say why (PEP-10:
leaving the rows out wouldn't do, as the change log holds copies); another Director with the
Export permission can make the export. The app's own visibility functions over every
case, inquiry, document, team record and PEP file and every person's client data tell when it
happens: the page says so and the access-log entry for the export records it. The snapshot is one transaction
for the whole download, so it holds a connection (and holds back vacuum) until the last byte is
sent; CSV text is raw, as recorded (the README warns against opening it in a spreadsheet).
Every export is logged before anything is sent, and a refused one as access denied; a failure part
way cuts the download off rather than finishing the zip.

### Reports

The aggregate reports (RPT-1 to RPT-6, built in stage 10a as `ReportDal`) are queries over the
tables above; they return counts only, never a name, number or free text. Directors and Reporters
run them (`mcm.can_run_reports`). Periods are MCM's dates, both ends included. Tables over a lookup
or fixed list (inquiry and activity types, categories, intake decisions, referral statuses, task
timeliness) list every current value, 0 included, and a retired one only when it has a count; the
others (channels, age groups, agencies, languages) list only values that have a count. Tips are
the tip row of inquiries by type and the passed-to-an-agency row of activities by type, not a
table of their own, so no count shows in two tables. Case subjects
are counted as adult, minor or not known (`mcm.subject_age_group`, as CASE-18 but never guessing).
Closure reasons are free text, so they aren't counted; the closing category is.

Small counts (RPT-5) are hidden in the business layer before anything is shown or exported: a
count from 1 up to one less than the `report_min_count` setting (default 3, 2 to 10) shows as
"<N", and a row or column with exactly one hidden count also withholds its next smallest ("–"),
repeated until nothing changes. The tag report (RPT-6) counts each case once per tag, a tag
including the tags below it, by the tags at closure (cases closed in the period; tags removed at
closure don't count) or by any tag applied during the case (cases open at any time in the period).
A parent tag and the tags below it are checked as a line: with exactly one hidden child, the next
smallest child is withheld, or the parent itself when no other child has a count. Counts shared
between tables are kept consistent: a closing category hidden in "cases closed" is withheld in the
opening-and-closing table (whose columns add up to it). Only tables whose total means something show
one (not task timeliness), and only those are checked against their total. Every run is logged as a report and every CSV as an export.

HIST-3 (migration `0044_back_entered_reports.sql`): the statistics and tag reports count records
entered from the paper files unless "Include records entered from paper" is unticked. Then their
paper past is left out, and the work done on them in the app is not: the opening of a back-entered
case and the receipt of a back-entered inquiry are always paper; a closure, intake, activity (and
interpreter), referral or completed task on one is paper when dated before the day the record was
entered (`mcm.from_paper(case, inquiry, day)`), so a paper closure recorded for that very day counts
as live. An intake goes with the case it opened, so a live case opened from a paper inquiry counts as
live with its intake; overdue tasks are always live. In the tag report's "any time" mode a
back-entered case counts for the time it was open from the day it was entered. The page title, the
CSV (its name, and a first line in the statistics file) and the access-log entry say when they were
left out.
Running a period both ways shows how many paper records it has, a difference small-count
suppression (RPT-5) doesn't check; like comparing overlapping periods, this is left to MCM's judgment
about who holds the Reporter role.

### Feedback from testing

`feedback` (migration `0049_feedback.sql`): free-text feedback about the app, taken only on
development and test databases (the Feedback button in the top bar; the data layer refuses it
elsewhere). Besides the text the app records when, the app user (id and display name at the time),
the page's route pattern and component name (never its address: no record ids or query strings)
and the build. What was sent can't be changed (trigger), and the app login can't update or delete
rows. The body is left out of the change log (free text could hold client details despite the
form's warning), so deleting a row as `mcm_owner` removes it for good. A triage agent reads it with its own login,
`mcm_triage` (`deploy/db/feedback-triage.sql`), which may set only `status`, `issue_url` and
`reply`; `replied_at` follows the reply. Users see their own feedback with its status and
reply; Administrators see everyone's (access-logged). See `deploy/runbooks/feedback-triage.md`.

## Mapping from MCM's planning document

| MCM document | This model |
|---|---|
| Contact | `person` (+ `contact_method`, `person_language`, `consent`) |
| Inquiry, Intake | `inquiry` (+ `inquiry_help_request`, `inquiry_tip`, `inquiry_intake_form`, `inquiry_intake_contact`), `intake` |
| Case | `case` (+ `case_assignment`, `external_reference`, `status_history`) |
| Contact-Case Role table | `case_participant` |
| Activity, Referral, Task, Document | `activity`, `referral`, `task`, `document` + `document_link` |
| Tip | an `inquiry` of the tip type, with `inquiry_tip` |
| "Who changed a record and when" | `audit.change_log` (every write), `status_history`, `created_by`/`updated_by` |
| "Log access and changes" | `audit.access_log`, `audit.change_log` |
| Missing-person identifiers | `missing_person_profile` |
| (new) Team languages, skills and affiliations | `person_affiliation`, `person_language`, `person_skill` |
