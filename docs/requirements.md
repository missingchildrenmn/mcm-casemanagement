# Requirements

Working name: **MCM Case Manager**. Status: draft for review, December 2026. Updated with MCM's
answers to the open questions (see [plan.md](plan.md) section 9).

Sources: MCM's planning document *Case Management Database: Options and Implementation Plan*
(December 2026; not stored in this repository), MCM's answers to our questions, and the research
in [research.md](research.md). The data model is in [data-model.md](data-model.md); how we build
it is in [plan.md](plan.md).

## 1. Context

Missing Children Minnesota (MCM) is a small, all-volunteer nonprofit, about 30 years old. Its
mission is to help locate missing children, give advocacy and support to their families, and
educate the public. Family Support Persons (FSPs) take calls from families and others, support
families during a search, work with law enforcement and partner agencies, and follow up.

Today records are almost entirely on paper. There is no shared system that keeps a caller's
history together with their inquiries, cases, referrals, tips, documents and follow-ups. This
system fills that gap.

Scale and shape:

- **5 named users now, possibly 10 later.** Most are case workers or read-only. A 2–3 person
  intake team handles incoming inquiries and new cases together.
- **Personal devices only**: volunteers use their own phones, tablets and computers. MCM does
  not manage these devices.
- **About 100 inquiries and 40 cases a year, with about 5 people per case.** Even 30 years of
  history would be a small database. Files are mostly scans, screenshots, email files, PDFs and
  photos.
- Nobody is paid to run IT. MCM owns the system; volunteers (initially Rockford Lhotka, possibly
  others, as with KidsIdKit) build and run it. It has to be easy to use with little training,
  and documented well enough that another volunteer can take it over.

## 2. Users, roles and access

### Roles

People sign in with their own Microsoft, Google or Apple account, which only proves who they are.
Roles and permissions are kept in the app's own database and assigned by the Administrator when
approving a request for access (ADM-2, ADM-5 to ADM-10). One person can hold several roles.

| Role | Can do |
|---|---|
| **Director** | Everything: all inquiries, cases, tips (including protected sources) and documents. Assigns people to cases, approves case closure, maintains affiliations and the team directory. (MCM's Executive Director and anyone she designates.) |
| **Intake team** | All inquiries; intake assessments and the decision to open a case; recording and reviewing new tips, which they see for 48 hours after a tip is recorded (TIP-12), and in that time attaching a tip to any case, including cases they aren't assigned to (TIP-5); repeat callers; the professional directory (PRO-5). Otherwise sees cases only when assigned to them. Case workers and Directors can do all of this too. |
| **Case worker** | Everything the intake team can do, plus: cases assigned to them, with edit or read-only access as the assignment says, and the inquiries, people, documents and tasks linked to those cases; all tips not attached to a case (TIP-12); after a tip's first 48 hours, attaching it to cases they have edit access to (TIP-5). |
| **Administrator** | Technical administration: lookup lists, settings, the audit log, who has which role. Does not by itself grant access to any inquiry or case. |
| **Reporter** | De-identified, aggregate reports only (board and grant reporting). No access to records. |

Two extra permissions, granted to named people only:

- **Download**: save files to a device. Everyone else views files in the browser (SEC-10).
- **Export**: export identifiable data (ADM-3).

### Access to records

- **Every case is confidential.** A case, and everything that belongs only to it, is visible to
  the people assigned to it and to Directors, and to nobody else. There is no "visible to all"
  case.
- **Inquiries are less sensitive.** The intake team, case workers and Directors see all
  inquiries.
- **People** are visible to anyone who can see a record they're linked to; the intake team can
  search all people to recognize repeat callers.
- **Professionals are a shared resource** (PRO-5 to PRO-7). The work contact details and general
  notes of social workers, police officers and other professionals are visible to case workers,
  the intake team and Directors, whatever cases they're on. Their role in a case, and anything
  else from a case, still follows the case rules.
- **MCM's own people are protected** (TEAM-8 to TEAM-12). For anyone who has ever had a
  volunteer, staff or board affiliation, their history as a client is visible only to Directors
  and to people assigned to that specific case. This overrides every rule above, including the
  intake team's access to all inquiries. Co-workers see only their directory details.
- **Nobody sees their own file**: a user can't open inquiries or cases they take part in unless
  a Director explicitly assigns them (TEAM-11).
- **Case lookup for the intake team and case workers**: to attach a tip to a case they can't
  see, they can look up any case by number or subject name and see only its number, subject
  name(s), whether it's open or closed, its assigned case worker(s), and the case's tip contacts
  (the detective or other professional tips go to: name, agency and work contact details only)
  (CASE-11, CASE-31).
- **Tips** (TIP-12, TIP-13): for 48 hours after a tip is recorded, the whole intake team and all
  case workers see it. After that, a tip not attached to a case is visible to all case workers
  and Directors, and a tip attached to one or more cases is case content, visible to the assigned
  people of any of those cases and to Directors.
- **Source-protected tips** (TIP-2): the source's identity is visible to Directors, to the intake
  team and case workers during the first 48 hours, and then to the case workers with edit access
  to any of the tip's cases (or, for a tip not attached to a case, to all case workers). It never shows anywhere else,
  including the caller-history screen and other people's searches.
- **Background records** (criminal records and similar, BGC-1 to BGC-6) belong to a person's
  participation in one case. They are visible only to people who can see that case, and never
  appear on the person's general record, the caller-history screen or the case lookup.
- **PEPs** (previously encountered persons, PEP-1 to PEP-10) are a deliberate, narrow exception, requested and
  confirmed by MCM: case workers on any case linked to a PEP see that person's file,
  including the numbers of the other cases they're linked to and who leads each, but not those
  cases' contents. Directors see everything.
- **Board members** see aggregate, de-identified reports only, never records.

## 3. Definitions

These follow MCM's planning document. They matter because the system must not merge them.

- **Person**: anyone MCM records: a caller, a parent, a missing child or adult, a relative, a
  witness, a professional, and MCM's own staff, volunteers and board members. One person has
  one record, whatever their roles. "Contact" in MCM's document means a person who contacts MCM.
- **Affiliation**: a person's role with MCM itself (volunteer, staff, board member, ...), with
  dates. A person can have several, at once or over time: a former client can become a
  volunteer. "Client" is not entered; it follows from a person's inquiries and cases.
- **Team member**: a person with a current volunteer, staff or board affiliation, whether or
  not they use the system (TEAM-1).
- **PEP (previously encountered person)**: a person MCM has met in more than one matter, or
  knows from outside records, and keeps a file on so connections between cases aren't missed
  (PEP-1 to PEP-10). The term is deliberately neutral: being a PEP says nothing about guilt.
- **Inquiry**: one reason someone contacted MCM, of any kind (help request, tip, question, ...);
  its type says which. A person can have many inquiries. An
  inquiry may never become a case.
- **Intake**: an inquiry that may lead to a case, with MCM's intake form and the decision to
  accept, decline or refer it. Any inquiry can become one, on the first call or a later one.
- **Case**: accepted, ongoing work for a missing person and their family.
- **Activity**: something that happened: a call, meeting, research, email, law-enforcement
  contact or service provided.
- **Referral**: MCM sending a person or matter to another agency.
- **Tip / lead**: an inquiry of type "tip / information report": information received about a
  missing person's whereabouts or circumstances.
- **Document**: a file (scan, screenshot, email file, public record, image, form, letter)
  linked to a person, inquiry, case or tip.
- **Task**: a follow-up with an owner and a due date.

## 4. Functional requirements

Priority: **P** = in the proof of concept (POC); **M** = needed before real data goes in
(production v1); **L** = later.

### 4.1 People, languages and contact safety

| ID | Requirement | Pri |
|---|---|---|
| PER-1 | Create and edit a person: name, other names/aliases, date of birth or approximate age, gender, notes. | P |
| PER-2 | Record contact methods (phone, email, address, other), each with a **safe-to-use** flag and instructions ("texts only", "no voicemail", "after 6 pm"). | P |
| PER-3 | Show safe-contact instructions prominently wherever someone is about to contact the person. | P |
| PER-4 | Search people by any name or alias, phone, email or ID number, tolerant of misspellings and partial input. | P |
| PER-5 | Warn about likely duplicates when creating a person (similar name plus matching phone, email or date of birth), among the records the user can see. Matches with records in cases the user can't see go to the Directors instead (LINK-2). | P |
| PER-6 | Merge two person records that turn out to be the same person, keeping all links and history. | M |
| PER-7 | Record relationships between people (parent of, sibling of, guardian of, ...). | M |
| PER-8 | **Do-not-disclose** flag: the person's location or contact details must not be shared (for example an estranged adult who does not want to be found). The flag is shown on every screen that shows the person. | M |
| PER-9 | **Consent forms**: record each signed consent form: the case and subject it is for, who signed it and their relationship or authority (parent, guardian, conservator, ...), the date signed, which services it covers (CASE-27), how the signature was validated (CASE-32), any restrictions on media use the signer gave in writing (shown wherever publicity is recorded), a copy of the signed form, any legal documents behind the signer's authority (CASE-20), who checked it and when, and whether and when it was withdrawn. Most services need no consent; only the services in CASE-27 do. | M |
| PER-10 | Use neutral, observable descriptions; no free-form "flags" that label people (unreliable, mentally ill, ...). Enforced by design: no such field exists. | P |
| PER-11 | **Languages**: a person's primary language and other languages, whether they need an interpreter, and whether they can interpret in each (used for team members, TEAM-2). Shown next to safe-contact instructions (PER-3). | P |
| PER-12 | **Affiliations**: a person can have any number of affiliations with MCM (volunteer, staff, board member, or a more specific position such as Family Support Person, from a list the Administrator maintains), each with from/to dates, at the same time or one after another. Whether someone is a client is worked out from their inquiries and cases, not entered. | M |

### 4.2 MCM team directory

The team directory is a view of the people who currently have a volunteer, staff or board
affiliation. They are ordinary person records, so someone who was once a client and is now a
volunteer is one person.

| ID | Requirement | Pri |
|---|---|---|
| TEAM-1 | A directory of team members (people with a current volunteer, staff or board affiliation) showing their affiliations, languages (and whether they can interpret), skills, current trainings and certifications (names only), and how to reach them. A team member need not be a system user. | M |
| TEAM-2 | Find team members who speak a given language, for example when a client needs an interpreter. | M |
| TEAM-3 | Directors maintain affiliations, skills and directory details; all users can search the directory. **The directory shows only directory details**: a team member's past or present inquiries and cases as a client are never shown or hinted at there, and stay visible only under the normal inquiry and case rules (section 2). | M |
| TEAM-4 | **Skills**: a person can have any number of special skills (for example research, social work background), each with an optional note ("LCSW, 10 years in child protection"). Skills come from a list the Administrator maintains, with a definition for each; the redundancy warnings of ADM-4 apply to it. | M |
| TEAM-5 | Find team members by skill (for example "who has a social work background?"), alone or combined with language. | M |
| TEAM-6 | When a Director assigns case workers to a case, the list of people shows each one's skills and languages. | M |
| TEAM-7 | **Conflict-of-interest warning**: when a Director assigns someone to a case, the system warns if that person is a participant in the case, or has a recorded relationship (PER-7) with one of its participants. The Director can still assign them. | M |
| TEAM-8 | **Protected client history**: for any person who has ever had a team affiliation (volunteer, staff, board, current or former), everything about them as a client (inquiries where they were the caller or subject, case participation, tips they were the source of, background findings about them) is visible only to Directors and to users assigned to that specific case. This overrides the intake team's access to all inquiries (INQ-7). | M |
| TEAM-9 | For a protected person, search results and the caller-history screen show other users only directory details (name, contact methods, affiliations, languages, skills, affiliation types, trainings and certifications, screening types, incident types, milestone types, volunteer time types, professional types): no inquiries, cases, tasks or "linked to another case" notice (HOME-3). A co-worker looking up a phone number sees just that. | M |
| TEAM-10 | A new inquiry involving a protected person (as caller or subject) is protected as soon as it is saved. The intake team member who recorded it keeps access to that inquiry to finish handling it, and Directors get an alert (HOME-4) so they can decide who handles it from there. | M |
| TEAM-11 | **Nobody sees their own file**: a user can't open, search for or edit inquiries, cases, tips or findings in which they themselves are a participant, unless a Director explicitly assigns them to that case. The one exception is the full export (ADM-3), which holds everything. | M |
| TEAM-12 | Protection is automatic, based on affiliations; it doesn't depend on anyone remembering to set a flag. Adding a team affiliation to someone with existing client history protects that history from then on. | M |
| TEAM-13 | **Trainings and certifications**: for each team member, the trainings and certifications they hold (from a list the Administrator maintains, each with a definition and an optional standard validity period): date completed, issuer, certificate number, expiry date, notes, and a copy of the certificate attached. The redundancy warnings of ADM-4 apply to the list. | M |
| TEAM-14 | Directors maintain training records. A team member can see their own; other users see only the names of someone's current trainings and certifications in the directory. Certificate copies and details are visible only to Directors and the person. | M |
| TEAM-15 | **Expiry reminders**: before a certification expires (30 days by default, set by the Administrator), the person and the Directors get an alert and a content-free email (as TASK-3). | M |
| TEAM-16 | **Position minimums**: Directors define, for each position (an affiliation type, for example volunteer, Family Support Person, board member), the trainings and certifications it requires. Changing a position's minimums takes effect for everyone in that position, and the change is recorded in the change log. Search by training and the case-worker picker (TEAM-6) show current trainings too. | M |
| TEAM-17 | **Screenings** (background checks on MCM's own team members; not the same as background findings on case participants, BGC): any number per person: screening type (from a list the Administrator maintains, for example criminal background check, child abuse registry check, sex offender registry check), who ran it, date requested, date completed, status (pending, cleared, needs review, expired), expiry date, notes, and the result document attached. | M |
| TEAM-18 | Screening details, results and documents are visible only to Directors. The person can see whether their own screening is current or due, but not the details. Screenings never appear in the directory. | M |
| TEAM-19 | Each screening type has an optional validity period. MCM's expiry policy isn't set yet: until it is, the period is left blank and nothing expires automatically. Once a period is entered, expiry dates are calculated from it (a Director can override one with a reason). | M |
| TEAM-20 | **Screening overview** for Directors: every team member with their screening status and expiry, and their reference letters (TEAM-23), flagging missing, pending, expiring (within the reminder period) and expired. Directors get an alert and a content-free email before a screening expires (as TEAM-15). | M |
| TEAM-21 | When a Director assigns someone to a case whose screening isn't current (missing, pending, needs review or expired), the system warns; the Director can still assign them. | M |
| TEAM-22 | **Reference letters**: any number per team member: referee's name, relationship to the member, contact details, date received, who checked it and when, notes, and the letter attached. Visible only to Directors. | M |
| TEAM-23 | Each team member is expected to have a set number of references (2 by default, set by the Administrator). The screening overview (TEAM-20) also flags team members with fewer references than expected. | M |
| TEAM-24 | **Compliance report** for Directors: every team member, for each position they hold, each required training or certification marked current, expiring soon (within the reminder period), expired or missing, and an overall in or out of compliance. Filter by position, person or status; export for Directors. | M |
| TEAM-25 | When a Director assigns someone to a case who is out of compliance for any position they hold, the system warns (as TEAM-21); the Director can still assign them. | M |
| TEAM-26 | **Incidents and reprimands**: any number per team member: date, type (incident, verbal warning, written reprimand, suspension, other, from a list the Administrator maintains), a factual description (no labels, as PER-10), who reported it, action taken, follow-up and resolution, open or resolved, when the member was told or acknowledged it, and documents attached. Optionally linked to a case it concerns; the link doesn't make the entry visible to that case's workers. | M |
| TEAM-27 | Incidents and reprimands are visible only to Directors; members can't see their own (MCM's decision). They never appear in the directory, the case-worker picker, the compliance report or any other report. Every view is recorded in the access log. Corrections are edits, with the earlier text kept in the change log; nothing is deleted except under a retention policy. | M |
| TEAM-28 | **Member timeline**: one date-ordered view per team member, built from what is already recorded, with nothing entered twice: positions and affiliations started and ended (PER-12), trainings and certifications completed and expired, screenings completed and expired, references received, case assignments started and ended, incidents and reprimands, and other milestones (TEAM-29). | M |
| TEAM-29 | **Other milestones**: Directors can record milestones that aren't captured elsewhere (for example completed onboarding, first case, years of service, recognition), each with a type from a list the Administrator maintains, a date and a note. | M |
| TEAM-30 | Directors see the full timeline. A member sees their own positions, trainings, certifications and milestones, but not screening details, references or incidents (TEAM-18, TEAM-22, TEAM-27). | M |

#### Volunteer hours

Team members log the time they give MCM. It has to be quick: a few taps, not a timesheet.

| ID | Requirement | Pri |
|---|---|---|
| VOL-1 | A time entry is: date (defaults to today), hours, type (a short list the Administrator maintains, for example case work, intake/phones, training, events/outreach, admin, board), and optionally a note and a link to one of the person's own cases. Nothing else is required. | M |
| VOL-2 | "Log time" on the "my work" screen; it remembers the last type used, so a typical entry is: tap, enter hours, save. Works well on a phone. | M |
| VOL-3 | An entry can cover a period instead of a day (for example "6 hours, week of December 8"), for people who prefer to log in lumps. | M |
| VOL-4 | When a case worker records an activity with a duration (ACT-1), the system offers to add it to their hours, so nothing is entered twice. | M |
| VOL-5 | People see and edit only their own entries. Directors see everyone's, can correct them, and can enter hours for team members who don't use the system (for example board members). | M |
| VOL-6 | Reports: hours by person, type and period, and organization totals; optionally the value of volunteer time at an hourly rate the Administrator sets, for grant applications. A person's yearly total shows on their timeline (TEAM-28). | M |
| VOL-7 | An optional monthly "log your hours" reminder, off by default. | L |

### 4.3 Inquiries

Every incoming contact is an **inquiry**, whatever it turns out to be: a family asking for
help, a tip about a missing person, a general question. What kind of inquiry it is is its
**type**, which can be left open at first and changed at any time. Different types have
different details, so an inquiry has a simple main tab for the call itself and optional tabs
for the details of each type.

| ID | Requirement | Pri |
|---|---|---|
| INQ-1 | **Main tab**, quick to fill in during or right after a call: date and time of the contact (**the only required field**; defaults to now), channel (phone, email, web form, in person, other), the caller's name and phone number as given (optional; anonymous is fine), **who it is about** (the missing person's name as given, and age or date of birth if known; optional), the **police case number** and agency if the caller has it (optional, but very valuable: it identifies the case reliably, INQ-11), type, and a description in the intake member's own words. The caller can be linked to a person record then or later (with the duplicate warning of PER-5), but doesn't have to be; the name and phone as given stay on the inquiry. Each inquiry gets an **inquiry number** in the case-number format with an "I-" prefix, `I-YY-MMDD-NN`, from the date it was received and its order among that day's inquiries (the third inquiry received on December 12, 2026 is `I-26-1212-03`); it is assigned when the inquiry is first saved and never changes. | P |
| INQ-2 | **Types** come from a list the Administrator maintains, for example: not yet classified (the default), help request, intake (INQ-13), tip / information report, general question, other. The type can be changed at any time without losing anything already entered on any tab; each change is kept in the record's history, and the record shows what it was first recorded as. | P |
| INQ-3 | **Detail tabs**: each type has its own tab of optional details (help request: INQ-4 to INQ-6; intake: INQ-13; tip: TIP-1 to TIP-10). The tabs for the inquiry's type are shown; any other tab can still be opened. Only the date and time are ever required. On a phone the tabs become sections that open one at a time. | P |
| INQ-4 | **Help request details**: the missing person (subject), last confirmed contact, evidence status, triage priority, and disposition (information given, referred, intake started, insufficient actionable information, duplicate, out of scope, other). | P |
| INQ-5 | Mark where each key fact came from: caller-reported, documented, confirmed by law enforcement, verified by MCM. | P |
| INQ-6 | Record the intake decision (CASE-1) on an intake or a help request. The inquiry's police case number and agency, if any, become the new case's law-enforcement external reference (CASE-6), and everything on its intake form goes on the case (INQ-13). | M |
| INQ-7 | Inquiries are visible to the intake team, case workers and Directors. Tips follow their own rule (TIP-12). Inquiries involving MCM's own people are protected (TEAM-8, TEAM-10). | P |
| INQ-8 | An inquiry closed for insufficient information can be reopened when new information arrives; reopening is recorded. | P |
| INQ-9 | A call that is both a request for help and a tip is recorded as two inquiries from the same call, linked to each other. | M |
| INQ-10 | **Review lists** for the intake team: inquiries not yet classified, open help requests, open intakes, and tips recorded in the last 48 hours that are not attached to a case (TIP-9), oldest first. | P |
| INQ-11 | **Automatic case match**: as soon as a name is entered in "who it is about" (or as a help request's subject), or a police case number is entered, the inquiry form searches existing cases, using the limited case lookup (CASE-11): by subject name, including other names and aliases and tolerant of misspellings (as PER-4), and by the law-enforcement report numbers recorded on cases (CASE-6), ignoring spaces, dashes and letter case. A police case number match is shown first, as the most reliable. Matches appear beside the form with only what the lookup shows: case number, subject name(s), open or closed, lead contact and tip contacts. For a tip, one tap attaches it to the matched case (TIP-5) and shows who to pass it to (TIP-11). For any other type, the match warns that the person may already have a case, naming its lead contact, so the intake member can reach them instead of starting a duplicate intake. The intake team can also run the case lookup by hand. | M |
| INQ-13 | **Intake form**: an intake is a type of inquiry, and has MCM's paper intake form as its tab: the missing person's name, date of birth, sex and gender identity; when and where they were last seen; description and identifying features; the reporting police agency with its officer, address and other jurisdictions, and the NCIC and NCMEC numbers; vehicle; history; the person requesting assistance; and additional permitted contacts. Any inquiry can **become an intake**, on the first call or a later one, starting from what the call already gave. Nothing on the form is required, it can be **filled in over any number of calls** by anyone who can edit the inquiry, and the inquiry shows **what is still blank** so the next caller can be asked. When the intake is accepted, everything goes on the case **without retyping**: the people as participants (after saying whether each is someone already on record, PER-5), the missing-person profile (CASE-5), the reference numbers (CASE-6) and the vehicle (LINK-1). The form then stays on the inquiry as it was, and changes are made on the case. A protected source (TIP-2) is never put on the form. | M |

### 4.4 Caller history (the "front door")

| ID | Requirement | Pri |
|---|---|---|
| HOME-1 | From a search result, one screen shows the person's safe-contact instructions, languages, flags, prior inquiries and the cases the user may see (with status), recent activities, and open tasks. MCM's goal: an FSP on a call sees this within a minute or two. | P |
| HOME-2 | A "my work" screen: my unread alerts, my open tasks (overdue first), my open inquiries and cases, recently viewed records. | P |
| HOME-4 | Alerts: the system can alert specific users about events (first use: new tips, TIP-6). An alert shows on "my work" until it is read, links to the record (only if the user may see it), and can also send a content-free email. | M |
| HOME-3 | When a person is linked to a case the user may not see, the screen says so ("linked to 1 other case; ask a Director") without showing anything about that case, so repeat callers are recognized without breaking case confidentiality. Never shown for MCM's own people (TEAM-9). | M |

### 4.5 Intakes and cases

| ID | Requirement | Pri |
|---|---|---|
| CASE-1 | Intake assessment form with a decision (accept, decline, refer) and the reason. The fields follow MCM's paper intake form (INQ-13). | M |
| CASE-2 | The intake team decides together; the system records the decision, who recorded it and when. Acceptance creates a case with a unique **case number** in MCM's format, YY-MMDD-NN: the two-digit year, month and day the intake was done and the case opened, then the order it was opened that day, each padded with a leading zero (the second case opened on December 12, 2026 is `26-1212-02`). The app assigns the number; two people opening cases at once can't get the same one, and the number never changes afterwards. Should a day ever have more than 99 cases, the last part grows to three digits. | M |
| CASE-3 | Case fields: category at opening and at closing (CASE-12 to CASE-14), tags (CASE-15, CASE-16), subject(s), status, assigned case workers, key dates (missing since, reported, opened, located, closed), closure reason. | M |
| CASE-4 | Case participants: any number of people, each with a role on the case (subject, reporting party, parent/guardian, relative, permitted contact, law-enforcement contact, ...). | M |
| CASE-5 | Missing-person profile for a subject: physical description, distinguishing features, photos, last seen (when, where, circumstances, clothing, who with), school, associates, history and risk factors: everything about the missing person on the intake form (INQ-13). | M |
| CASE-6 | External references: law-enforcement agency and report number, NCIC number (the FBI National Crime Information Center missing-person record entered by law enforcement), NCMEC case number, NamUs case number, other. A law-enforcement reference can name only the agency until there is a number. | M |
| CASE-7 | Status history: every status change with who, when and why. A case worker **requests** closure with a reason; a Director approves it (a setting, on by default, so MCM can turn it off). Reopening needs a reason and is done by a Director or the intake team. | M |
| CASE-8 | **Case-level access**: Directors assign any number of case workers to a case, each with edit or read-only access, and can add or remove people at any time. Only the people assigned and Directors can see the case and what belongs to it (section 2). Removing someone ends their assignment rather than deleting it, so the case shows who has worked on it and when. | M |
| CASE-26 | **Lead contact**: one assigned case worker, with edit access, is the case's lead contact. An open case always has a lead: the first case worker assigned becomes the lead, and removing the lead requires a Director to choose a new one in the same step. Directors can change the lead at any time; each change is kept in the case's history. The lead is shown first on the case, in the case lookup (CASE-11), and on their "my work" screen. Being lead doesn't change access or alerts: all assigned case workers and Directors still see the case and get alerts. | M |
| CASE-9 | A case timeline: activities, tips, referrals, documents, tasks and status changes in date order. | M |
| CASE-10 | Standard follow-up tasks created automatically when a case opens or changes status (for example "48-hour check-in"), from templates the Administrator maintains. | L |
| CASE-11 | **Limited case lookup** for the intake team and case workers: search all cases by case number, police case number (CASE-6) or subject name (including other names and aliases, tolerant of misspellings), by hand or automatically from an inquiry (INQ-11); results show only case number, subject name(s), open or closed, the lead contact and other assigned case worker(s), and the case's tip contacts (CASE-31), and nothing else from the case. If a case's subject is a protected person (TEAM-8), the lookup shows only "a matching case exists: contact a Director", with no number or names. Each lookup, by hand or automatic, is recorded in the access log. | M |
| CASE-31 | **Tip contacts**: each case can name the professionals that tips about it should go to, usually the detective or officer handling it. A case participant with the law-enforcement contact role is a tip contact by default; the lead contact or a Director can add others (another professional on the case) or turn one off, for example when the agency wants tips to come only through MCM's case worker. The limited case lookup (CASE-11) shows each tip contact's name, agency, title and work contact details (PRO-5), and nothing about their role in the case or anything else from it. A case with no tip contact shows "Pass tips to the lead contact" instead. | M |

#### Categories and tags

A case has one **category**, the kind of case, and any number of **tags** that add context.
Tags exist for reporting: they give every case structured, countable information, so they are
a controlled list with definitions, not free text.
The category when the case opened and the category when it closed are both kept, because what
MCM learns during a case can change what kind of case it was.

Starting categories: stranger abduction; acquaintance abduction; non-custodial family member
abduction; runaway; lost, injured or otherwise missing; benign missing. Whether the missing
person is an adult or a minor is not a category; it comes from their age (CASE-18).

Starting tags: sex trafficking; labor trafficking; criminal labor trafficking; luring; sexual
exploitation; vulnerable (with more specific tags under it, for example ADHD).

| ID | Requirement | Pri |
|---|---|---|
| CASE-12 | Every case gets a category when it is opened (required). This **opening category** is kept as it was and never changes. | M |
| CASE-13 | Every case gets a category when it is closed (required, part of the closure request a Director approves, CASE-7). This **closing category** may differ from the opening category. Both are on the record and in reports. | M |
| CASE-14 | While a case is open, its current category can be changed with a reason; each change (from, to, reason, who, when) is kept in the case's history. The closing category defaults to the current category. *(Recommendation; MCM to confirm.)* | M |
| CASE-15 | A case can have any number of tags. Tags form a hierarchy up to **three levels** deep (a tag, its sub-tags, and their sub-tags, for example "Vulnerable: Medical: ADHD"). A case can carry a tag at any level, and more than one tag from the same branch. | M |
| CASE-16 | The case shows its tag history: each tag added or removed, with who and when. Removed tags stay in the history. No reason is asked for. | M |
| CASE-17 | Categories and tags are lists the Administrator maintains (ADM-1), seeded with MCM's values. Users pick from the lists; they can't create tags while working a case. Values in use are retired, never deleted, so old cases keep their meaning. | M |
| CASE-22 | Every category and tag has a short definition, shown when a user picks it, so different case workers apply it the same way. | M |
| CASE-24 | **Tag entry stays simple, especially on a phone.** Search first: typing part of a tag (or one of its keywords) lists matching tags with their path and definition, and one tap adds a tag. Browsing is the fallback, one level at a time (one level per screen on a phone), never the whole tree at once. The case's tags show as chips with their short path; tapping one removes it. The most-used tags are listed first when browsing (by simple counts). The picker hints, without blocking, when a parent tag is added while one of its sub-tags is already on the case. | M |
| CASE-25 | Each tag can have search keywords (for example "ADD", "attention" for ADHD), maintained by the Administrator. | M |
| CASE-23 | When a case worker requests closure, the request shows the case's current tags and asks them to confirm or adjust them, so the tags at closure are reviewed. It is a checklist: each current tag with keep or remove. | M |
#### Signed consent for public-facing services

Most of MCM's services need no consent form. The services that make a case public need a
properly signed one. MCM uses one consent form for this, for minors and adults alike; there is
no separate publicity authorization.

| ID | Requirement | Pri |
|---|---|---|
| CASE-27 | **Services that need signed consent**: search assistance, creating flyers or posters, putting out alerts, and posting MCM content on social media. The list is maintained by the Administrator (ADM-1), and each activity type and publicity type can name the service it belongs to. | M |
| CASE-28 | Search assistance (activities of that type) and flyers, alerts and social media posts (publicity records, CASE-19) can't be approved or recorded as done unless a current, signed and validated (CASE-32) consent form covering that service is on file for the case (PER-9). A consent form stays valid until it is withdrawn; it doesn't expire. The server enforces this. Until one is on file, the case shows a clear notice ("No signed and validated consent: no search assistance, flyers, alerts or social media"). | M |
| CASE-29 | **Sharing public information needs no consent**: a case worker can share reliable public information, such as a news story or a law-enforcement press release, without a signed form. It is recorded as publicity of type "shared public information", with the source (link or copy). | M |
| CASE-30 | **Take-down tasks**: when a consent form is withdrawn, or when the case is closed, the app creates tasks for the case's lead contact (CASE-26) to take down each active flyer, alert and social media post (publicity records with no end date) and to stop search assistance. Each task links to its publicity record; completing it records the end date. When a correction to a form stopped it from counting, its tasks are cancelled once the form is checked again. | M |
| CASE-32 | **Validated signature**: a consent form, for a minor or an adult, counts as current only once its signature is validated and someone at MCM has checked it. It is validated by a **notary** (recording the notary block: date notarized, state, county, notary's name and title, commission expiry; the commission can't have expired before that date) or by a **selfie of the signer with their government ID**, which the checker compares with the form. For a selfie the app records that it was used, who checked it and when; the selfie itself isn't kept in the app, and no ID number is recorded. | M |

#### Adult cases

Most cases involve minors, but some involve adults, and MCM's rules differ. For example, MCM
can't put out a poster for a missing adult unless someone with legal authority (a
conservatorship, power of attorney or similar) has signed the consent form.

| ID | Requirement | Pri |
|---|---|---|
| CASE-18 | Each subject of a case is shown as **adult** or **minor**, worked out from their date of birth (or approximate age) and the date they went missing. It never changes as time passes: a child missing for years is still a minor case. If neither is known, a case worker sets it by hand, with a reason. Reports can count adult and minor cases. | M |
| CASE-19 | **Publicity record**: posters, flyers, alerts, social media posts, press releases and similar outreach about a case, with type, where and when it ran, when it ended, who approved it, and copies attached as documents. | M |
| CASE-20 | **Consent for an adult**: the consent form (PER-9) must be signed by someone with legal authority for the adult, and records that authority (conservatorship, power of attorney, guardianship, court order, other). MCM must see the legal document(s) that prove it exists: copies are attached to the consent form, with who checked them and when. Until the documents are attached and checked, the form doesn't count as current (CASE-28). | M |
| CASE-21 | Adult cases show a clear notice ("Adult: no search assistance, posters, alerts or social media without a consent form signed by someone with legal authority") until such a form is on file. | M |

Decided by MCM:

1. Age when the person went missing decides. A child who went missing years ago and is now an
   adult stays a child case; adult rules don't apply.
2. Who may sign the consent form is the only adult-specific rule for now. (The do-not-disclose
   flag, PER-8, separately covers estranged adults who don't want to be found.)
3. There is one consent form; no separate publicity authorization. For an adult, MCM sees the
   conservatorship or power of attorney documents before relying on it.
4. Withdrawing consent or closing the case creates take-down tasks (CASE-30).
5. A consent form stays valid until withdrawn.
6. MCM can't make posters or do anything else in CASE-27 until the form is signed and notarized, or
   validated with a selfie that includes the signer's government ID (CASE-32).

#### Background records on case participants

Case workers sometimes look up criminal and other public records about people related to a
case, and record what they found as it relates to that case.

| ID | Requirement | Pri |
|---|---|---|
| BGC-1 | Record a background finding on a person's participation in a case: source (for example state court records, a sex offender registry, a protection-order record, another state's records), record type (criminal case, arrest, warrant, protection order, registry entry, other), jurisdiction, record or case number, date of the record, offense or description, disposition or status, who checked and when, notes. | M |
| BGC-2 | Each finding records **what it was matched on** (name, date of birth, address, photo, other) and the **match confidence** (confirmed, likely, possible), so a same-name record isn't mistaken for a fact about this person. Possible matches are shown as such wherever the finding appears. | M |
| BGC-3 | Findings belong to the person's participation in that one case. They are visible only to people who can see the case, and never shown on the person's general record, the caller-history screen, the case lookup (CASE-11) or in another case the person is part of. | M |
| BGC-4 | Copies of the records found (screenshots, PDFs) can be attached to a finding as documents. | M |
| BGC-5 | Findings are factual: what the record says, not a judgment about the person (as PER-10). There are no free-text "risk" labels on the person. | M |
| BGC-6 | Viewing a finding is recorded in the access log and appears in the case access report (AUD-9). Findings are destroyed with their case under a retention policy. | M |

#### Previously encountered persons (PEPs)

Some people turn up in several missing-person cases, sometimes with a history MCM learns about
from outside its own caseload: missing-person incidents MCM didn't handle, and allegations or
charges in other matters. MCM wants to keep a file on such a person, report on it, and have
case workers alerted, with case numbers, wherever the person comes up.

| ID | Requirement | Pri |
|---|---|---|
| PEP-1 | A Director can designate a person as a **PEP**, with a reason, and can close the designation later (also with a reason). Anyone who can see a case can ask a Director to designate someone linked to it; the request is an alert to Directors. | M |
| PEP-2 | The **PEP file** gathers everything the person is linked to in MCM's records: cases (with their role in each), inquiries and tips (as caller, subject or source). It updates itself as links are added. | M |
| PEP-3 | **Outside records** on the file, for things outside MCM's caseload: kind (missing-person incident not in MCM's caseload, allegation, charge, conviction, protection order, other), date, jurisdiction, record or case number, description, people involved (linked person records or names), source (public record, law enforcement, news report, family report, other), and documents attached. | M |
| PEP-4 | **Accused is not convicted**: every allegation or charge records its status (alleged, charged, convicted, dismissed, unknown), and the file shows that status wherever the record appears. Every outside record also records what it was matched on and the match confidence (confirmed, likely, possible), as BGC-2. Descriptions are factual (PER-10). | M |
| PEP-5 | **Alerts with case numbers**: when a PEP is linked to a case, inquiry or tip (as a participant, caller, subject or tip source), the lead and assigned case workers of that case and the Directors get an alert naming the case numbers of the person's other cases; the leads of the person's other open cases get an alert naming the new case number. Alert emails stay content-free (TASK-3); the case numbers are shown in the app. | M |
| PEP-6 | **Who sees the file**: Directors see all of it. Case workers assigned to any case linked to the person see the file: the outside records, and the numbers, categories, status and lead of the linked cases, but nothing inside cases they aren't assigned to (to learn more, they contact that case's lead). The intake team sees that a person is a PEP when the person comes up in search or an inquiry, but not the file. *(Exception to case confidentiality requested and confirmed by MCM's Executive Director, December 2026.)* | M |
| PEP-7 | **Catching re-entry**: creating or searching for a person who looks like a PEP (PER-5 matching on names, aliases, date of birth, contact details) warns "possible match with a PEP", so a duplicate record doesn't hide the link. | M |
| PEP-8 | **Reports**: the PEP file as a report (linked cases with role, category, status and dates; outside records; a combined timeline), and a list of all PEPs with counts of linked cases and outside records. Directors, and case workers for the files they can see. | M |
| PEP-9 | Every view of a file is recorded in the access log and appears in the access report for the person (AUD-9). | M |
| PEP-10 | PEPs are never shown as such in de-identified reports, and the designation is never visible to the person through any channel MCM controls, a full export (ADM-3) included: a Director who is or was a PEP, or was proposed as one, can't make one. | M |
| PEP-11 | **Director's consolidated file**: Directors see one file of everything MCM knows about a PEP. It includes, automatically, from every case and record: their role in each case, background findings from every case (BGC), tips where they were the source or subject, activities they took part in, documents linked to them in any case, relationships, and all names, aliases, contact details, addresses and vehicles (including from merged duplicate records); plus the outside records (PEP-3) and the Director's own material (PEP-12, PEP-13). | M |
| PEP-12 | **Case-independent material**: Directors can add notes and documents to the file that aren't tied to any case, as well as outside records. | M |
| PEP-13 | **Summary and highlights**: Directors can write and keep current a summary at the top of the file (an overview of the person and the pattern), and mark key items from any case as highlights so they stand out. Every edit is kept in the change log. | M |
| PEP-14 | **Two layers**: each item a Director adds is either "Directors only" or "shared with linked cases" (notes and documents default to Directors only; outside records default to shared, as PEP-6). Material drawn from cases is always Directors only in the consolidated file: it never exposes one case's contents to another case's workers. | M |
| PEP-15 | **Printable file**: Directors can produce a printable/PDF version of the consolidated file, choosing which sections to include, marked confidential on every page. Every export is recorded in the access log (AUD-2). | M |

#### Finding connections between cases

Cases that look unrelated can share a person. For example, a man with a history of domestic
violence fathers children with several women and disappears with the children; each mother
contacts MCM separately, the mothers may not know each other, and each case worker enters the
father separately, perhaps spelled differently and with a different address. Case
confidentiality means no case worker can see the other cases. The system has to surface the
possible connection to the Directors, who can see everything. All matching is deterministic
(comparisons of names and identifiers); no AI is involved (AI-1).

| ID | Requirement | Pri |
|---|---|---|
| LINK-1 | **Identifiers used for matching**: names and aliases, date of birth or approximate age, phone numbers, email addresses, street addresses, social media accounts, and **vehicles** (year, make, model, color, plate and state, recorded on a person). | M |
| LINK-2 | **Cross-case match check**: whenever a person is added to a case, inquiry or tip, or their identifiers change, the system compares them with every person record in the system, whatever case they're in. A likely match (similar name or alias plus at least one matching identifier, or an exact match on a strong identifier such as phone, email, plate or date of birth with a similar name) involving a case the user can't see raises an alert to the **Directors only**; the user isn't told about cases they can't see. A nightly run repeats the check, so matches that build up over time (for example a phone number added later) are found too. | M |
| LINK-3 | **Possible connections review** for Directors: each candidate pair shows the two people, their cases (numbers, categories, status, leads) and what matched ("same phone; name similar; both non-custodial family member abduction"). The Director decides: **same person** (merge the records, PER-6, and optionally designate a PEP, PEP-1), **related cases** (LINK-4), or **not the same person** (the pair isn't raised again unless a new identifier matches). Each decision is recorded. | M |
| LINK-4 | **Related cases**: a Director can link cases as related, with a reason. The lead and assigned case workers of each linked case see the related cases' numbers and leads (not their contents), like PEPs (PEP-6), and get an alert when the link is made. | M |
| LINK-5 | **Families stay separate**: linking cases or merging a shared person never shares one family's information with another. Each family's details stay in their own case; Directors decide what coordination happens and record it as activities. | M |
| LINK-6 | Matches between a client record and a protected MCM team member (TEAM-8) go to Directors like any other, and are never shown to anyone else. | M |

### 4.6 Activities

| ID | Requirement | Pri |
|---|---|---|
| ACT-1 | Record an activity on an inquiry (of any type, including an unattached tip) or a case: type, when, duration, who took part, narrative, next steps, information source (see INQ-5). | P |
| ACT-2 | Optionally create a follow-up task from the activity's next steps. | P |
| ACT-3 | Activities are not deleted; corrections are edits, and the audit log keeps the previous text. | P |
| ACT-4 | Record when an interpreter was used, and who interpreted. | M |

### 4.7 Referrals

| ID | Requirement | Pri |
|---|---|---|
| REF-1 | Record a referral: agency (from a maintained list), date, reason, status (sent, accepted, declined, completed), outcome. | M |
| REF-2 | A follow-up task can be attached to a referral. | M |
| REF-3 | Agencies list with contact details, maintained by the Administrator. | M |

#### Professional contacts

MCM works with reporters, attorneys, legal aid organizations, police officers, social workers,
CPS workers and others, and wants to know how often it has dealt with each person and
organization, and on which cases.

| ID | Requirement | Pri |
|---|---|---|
| PRO-1 | A professional is an ordinary person record with one or more **organization connections**: organization (law enforcement agency, county CPS, law firm, legal aid organization, news outlet, social services, advocacy organization, other), title, professional type (officer, detective, CPS worker, social worker, attorney, journalist, advocate, other, from a list the Administrator maintains), and from/to dates. | M |
| PRO-2 | Contacts are counted from what is already recorded, with nothing extra to enter: case participation (for example "law-enforcement contact" or "attorney" on a case), activities they took part in, referrals to their organization, and tips passed to their agency (TIP-3). | M |
| PRO-3 | **Professional contact report** for Directors: for each professional and each organization, the number of cases and contacts, first and last contact, and the case numbers; totals by professional type and organization type; filter by period, type and organization. Because it names people and lists case numbers, it is a Director report, not a de-identified one. | M |
| PRO-4 | A professional's own record shows their organizations and a count of contacts; the list of cases follows normal case access (a case worker sees only their own cases there). | M |
| PRO-5 | **Professional directory**: case workers, the intake team and Directors can search and see every professional (anyone with an organization connection, current or past, marked as such), whether or not they share a case: name, organizations with title and professional type, work contact details (contact methods tied to an organization connection), and general notes (PRO-6). Reporters can't. | M |
| PRO-6 | **General notes** on a professional, shared by everyone who can see the directory: what is useful to know when working with them ("handles missing-person cases for the county", "prefers email", "responds quickly after hours"). Each note shows who wrote it and when; its author or a Director can edit or remove it. The screen reminds users that these notes are not for case facts or client names. | M |
| PRO-7 | **What stays protected**: which cases a professional is on, their role in each case, case-specific notes, activities and anything else from a case follow case access (CASE-8), so the directory never shows or hints at a case the user can't see. Their personal (non-work) contact details, and anything about them as a client or a family member in a case, follow the normal person rules, including protected people (TEAM-8). | M |

### 4.8 Tips (inquiries of type tip)

A tip is an inquiry whose type is "tip / information report". It is recorded on the same main
tab as any inquiry (INQ-1); these requirements cover the tip details tab and what happens to a
tip afterwards.

| ID | Requirement | Pri |
|---|---|---|
| TIP-1 | **Tip details tab** (all optional): when the caller got the information (date/time, exact or approximate, for example "about three weeks ago"), where they got it (location, free text), confidentiality (TIP-2), verification status (starts as "unverified"; corroborated, verified, discounted, could not be verified) and follow-up owner. The intake member taking the call only needs the main tab; the rest is filled in later by whoever works the tip. | M |
| TIP-2 | Confidentiality levels: **standard** (the caller's identity is visible to anyone who can see the tip, and the tip shows in the caller's history); **source-protected** (the caller's identity, meaning their name, phone and linked person record, is visible only to Directors; to the intake team and case workers during the first 48 hours (TIP-12); after that, to the case workers with **edit** access to any of the tip's cases, or to all case workers if the tip is not attached to a case). For everyone else, including read-only case workers, a source-protected tip shows "Protected source" in place of the caller, and it never appears in the caller's history (INQ-7), person search results, a PEP's shared file or the professional contact report. Passing a source-protected tip to an agency (TIP-3) shows a reminder not to name the source without the case worker's or a Director's agreement. | M |
| TIP-3 | **Passing a tip to an agency** is an activity on the tip (type "passed to agency"): the agency (from the organization list, for example an out-of-state police department), the officer or person spoken to if known (a professional, PRO-1), how (phone, email, online form, in person), any reference number the agency gave, who at MCM did it and when. A tip can be passed to any number of agencies. | M |
| TIP-4 | A tip has a follow-up owner and can have tasks. The intake team reviews new tips. | M |
| TIP-5 | During the first 48 hours (TIP-12) the intake team and case workers can attach a tip to **any** case, whether or not they are assigned to it, choosing the case through the limited case lookup (CASE-11). After that, a case worker can attach it only to cases they have edit access to. Directors can attach a tip to any case at any time. A tip can be attached to more than one case (TIP-13). | M |
| TIP-6 | Attaching a tip to a case (each case, if more than one) makes it part of the case (visible to the case's assigned people and Directors) and **alerts** the case's assigned case worker(s) and the Director(s): an alert on their "my work" screen, a task to review the tip, and an email that says only that a new tip is waiting, with a link (no case number, names or tip content, as TASK-3). A tip recorded directly from a case alerts them the same way. | M |
| TIP-7 | Within the first 48 hours (TIP-12), the person who recorded a tip, like the rest of the intake team, can read and correct it even after it is attached to a case they can't see. They see nothing else in the case. After 48 hours they lose access unless they can see it in another way (for example as a case worker on that case). | M |
| TIP-8 | A tip can be detached from a case, for example when it was attached to the wrong one, and attached to another, by whoever could attach it there (TIP-5): the intake team and case workers during the first 48 hours, a case worker with edit access to that case after that, or a Director at any time. Every attach and detach is recorded in the change log. | M |
| TIP-9 | **Unattached tips**: tips about cases outside MCM's caseload, or about cases that may not exist, stay unattached. They can be passed to law enforcement or other agencies (TIP-3), attached to a case later, linked to a PEP (PEP-2), or closed as "could not be verified". They appear in the intake team's review list for their first 48 hours (INQ-10), and after that in a review list for case workers and Directors. | M |
| TIP-10 | **Tip activity log**: each tip shows a timeline of everything done with it: activities (calls, emails, follow-up with the caller, passing to agencies), type, status and verification changes, attachment to cases and documents added. | M |
| TIP-11 | **A tip about an existing case** goes to the case's tip contact without the intake member seeing the case: they find the case through the limited case lookup (CASE-11), attach the tip (TIP-5), pass it to the tip contact shown there, and record that as a "passed to agency" activity on the tip (TIP-3), which they can still open during the first 48 hours (TIP-7). The case's assigned case workers and Directors get the usual new-tip alert (TIP-6) and see that the tip has already been passed on. | M |
| TIP-12 | **Who sees a tip, over time**: for the first **48 hours** after a tip is recorded (a setting, default 48 hours), the whole intake team and all case workers see it, attached or not, including a protected source. After that, a tip that isn't attached to a case is visible to all case workers and Directors; a tip attached to one or more cases is visible to the assigned case workers of any of those cases and Directors, like any case content. The intake team, including whoever recorded it, no longer sees it unless they are also assigned to one of those cases. The 48 hours count from when the tip was recorded in the app, not from the time of the call, so a tip entered late still gets its intake window. | M |
| TIP-13 | **A tip about more than one case**, for example a sighting of two missing children together, or information about a person involved in several cases, is one tip attached to each of those cases, not copies. Each attachment records who attached it and when, and alerts that case's people (TIP-6). Everyone who can see the tip through any of its cases sees the whole tip, including the activities recorded on it, so the tip screen says that its activities are visible to every case it is attached to; follow-up that belongs to one case is recorded as an activity on that case. A user sees the numbers of only the tip's cases they can see; any others show as "also attached to 1 other case: ask a Director" (as HOME-3). A tip attached to two cases that aren't yet related (LINK-4) puts them in the Directors' possible-connections review (LINK-3). | M |

### 4.9 Documents

| ID | Requirement | Pri |
|---|---|---|
| DOC-1 | Upload a file and link it to a person, inquiry (including a tip), case or background finding (one file can link to several). Record source, date of the document, description and access classification. | P |
| DOC-2 | View images and PDFs in the browser. Show the headers and body of `.eml` and `.msg` email files and list their attachments. | P |
| DOC-3 | Saving a file to a device needs the Download permission; downloads are audited. | P |
| DOC-4 | Files keep their original bytes; a SHA-256 hash is stored so the file can be shown to be unchanged. | P |
| DOC-5 | Reject executable files (the must). Scanning uploads for malware is **optional**, off by default: MCM turns it on when it can afford the scanner's hosting (about 2 GB of memory; roughly 80 USD a month on Azure). Files stored while it is off are marked not scanned. | M |
| DOC-6 | Accept a KidsIdKit PDF or export file from a family as a document. (Structured import of KidsIdKit data into a missing-person profile is a possible later feature.) | L |
| DOC-7 | Emails and other material are captured by uploading files by hand. There is no automatic mailbox reading, extraction or summary. | P |
| DOC-8 | Upload from a phone or tablet, including taking a photo of a paper document. | P |
| DOC-9 | Each file is limited in size (default 100 MB, set by the Administrator), so a long video can't swell storage by accident. | P |

### 4.10 Tasks and reminders

| ID | Requirement | Pri |
|---|---|---|
| TASK-1 | Task: title, owner, due date, priority, status, linked record, completion (who, when, note). | P |
| TASK-2 | Overdue and due-soon tasks on the "my work" screen. | P |
| TASK-3 | Reminder emails say only that tasks are due and link to the system. They contain no names, case details or task titles. | M |
| TASK-4 | Directors can see and reassign anyone's tasks. | M |

### 4.11 Reporting

| ID | Requirement | Pri |
|---|---|---|
| RPT-1 | Counts by period: inquiries by type and channel, intakes and decisions, cases opened and closed (by opening category, closing category, tag, adult or minor, and closure reason), how opening categories compare with closing categories, activities by type, referrals by agency and outcome, tips received and forwarded, interpreter use by language. | M |
| RPT-2 | Follow-up timeliness: tasks completed on time versus late. | M |
| RPT-3 | All reports and statistics, including those for the board, are aggregate and de-identified. The Reporter role can see nothing else. | M |
| RPT-4 | Export report tables to CSV or Excel. | M |
| RPT-5 | Small counts are suppressed or banded so individuals can't be picked out. With about 40 cases a year this matters: a count of 1 or 2 can identify a family. | M |
| RPT-6 | Tag reports: count cases by tag at any level, where a tag's count includes cases with any tag below it (each case counted once per tag, however many of its sub-tags it has). A report can count either the tags a case had at closure or any tag applied during the case. Small-count suppression (RPT-5) applies. | M |

### 4.12 Administration

| ID | Requirement | Pri |
|---|---|---|
| ADM-1 | The Administrator maintains lookup lists in the app (inquiry types, channels, dispositions, case categories, case tags, closure reasons, activity types, publicity types, services that need consent, agencies, roles on a case, languages, skills, affiliation types, trainings and certifications, screening types, incident types, milestone types, volunteer time types, professional types, standard case tasks (CASE-10)). Values in use are retired, not deleted. | P |
| ADM-2 | **Sign-in with Microsoft, Google or Apple**: anyone can sign in with a Microsoft account (personal, work or school, from any organization, not only MCM's), a Google account or an Apple account. The account only identifies the person; it grants nothing. A user is recognized by the provider and the provider's permanent account id, never by email address (emails change, and Apple can hide the real address). | M |
| ADM-5 | **Request for access**: someone who signs in with an account the app doesn't know sees only a "Request access" screen, and nothing else in the app. To make a request they enter their name and an **access code** from the Administrator. A valid code sends the request to the Administrator; without one, no request is made. Until the request is approved the person sees only "Your request is waiting for approval". | M |
| ADM-6 | **Access codes**: the Administrator creates a code for a named person and gives it to them outside the app (in person, by phone or text). A code works once, expires after 7 days (a setting), and is shown only when created (the app keeps only a hash). After 5 wrong codes from one account in an hour, that account can't try again for an hour and the Administrator is alerted. | M |
| ADM-7 | **Approving a request**: the Administrator sees the request (the name entered, the provider, the name and email the provider reported, the code used and who it was made for) and approves or declines it. Approving creates the user (or adds the account to an existing user, ADM-9), links them to their person record (PER-12), sets the email address their content-free notices go to (TASK-3), and assigns their roles (section 1) and permissions (Download, Export). The user can then use the app. Declining tells the person only that the request wasn't approved. | M |
| ADM-8 | **Roles and permissions come from the app's database** and are checked on the server for every request, so a change takes effect within a minute, including in sessions already open. Disabling a user ends their sessions at once. Removing someone's access is done in the app; closing their Microsoft, Google or Apple account is not needed and not enough. | M |
| ADM-9 | **More than one account per user**: a user can have more than one sign-in account (for example Google on a phone and Microsoft on a laptop), each added through its own request and code. If someone loses access to an account, they sign in with another, use a new code, and the Administrator adds it to their existing user, so their history stays together. The Administrator can remove an account from a user. | M |
| ADM-10 | **Directors are told about access changes**: approving a request, adding an account to a user, and any change to roles or permissions alerts the Directors (content-free, as TASK-3) and appears in the access review (AUD-5). This covers an Administrator changing their own roles. | M |
| ADM-3 | Full export of all data (records and files) in an open format, so MCM is never locked in. Directors with the Export permission only, and audited. It includes records otherwise hidden from the Director making it (their own: TEAM-11); the page says so and the audit entry records it. A Director with a PEP file, or a request for one, about them can't make one (PEP-10), and isn't told why; another Director with the Export permission can (the Administrator can give it to one). | M |
| ADM-4 | **Redundancy warnings when editing tags, categories, skills and trainings.** Creating, renaming or moving a tag, or editing its keywords, warns about anything that looks redundant: the same name elsewhere in the hierarchy (ignoring case, spacing and punctuation; for example "ADHD" under two different parents), near-identical names (plurals, small spelling differences), a name that matches another tag's keyword or a keyword that matches another tag's name, a tag named the same as its parent or child, and a retired tag with the same name (offering to bring it back instead). Warnings show the similar tags with their full paths; the Administrator can still save. A "possible duplicates" list shows such overlaps in the existing lists at any time. The same checks apply to categories, skills and trainings. | M |

### 4.13 Historical records

| ID | Requirement | Pri |
|---|---|---|
| HIST-1 | Enter a past inquiry or case from paper with its original dates and outcome (including already closed), marked as back-entered, with who entered it and when. A back-entered case keeps the case number it already has on paper (checked for the YY-MMDD-NN format and for duplicates); the app numbers it only if it never had one. Back-entered inquiries are numbered from their original date received. | L |
| HIST-2 | Attach scans of the original paper file to a back-entered record. | L |
| HIST-3 | Back-entered records can be included in or left out of reports. | L |

Whether historical records will be entered is undecided; if so, probably only the last couple
of years. The model supports it from the start (original dates are separate from entry dates).

### 4.14 Retention and deletion

MCM's retention policy is under review; today records are kept indefinitely. Until a policy is
adopted, nothing is deleted. The design keeps permanent deletion possible so a policy can be
applied later.

What MCM has decided so far: **no open case is ever destroyed**. Closed cases are reduced to
statistics, with all personal information removed, after a period set for each closing category
(default 20 years). Every other kind of record has its own period.

| ID | Requirement | Pri |
|---|---|---|
| RET-1 | **Retention periods**: closed cases have a period for each closing category (default **20 years** from closing). Every other kind of record has its own period and its own action (destroy or reduce to statistics, RET-8), for example inquiries that never became cases, tips not attached to a case, and team-member records (screenings, references, incidents, training records). The Administrator sets them as the policy says. Until a period is set for a kind of record, it is kept indefinitely. | L |
| RET-2 | A retention review lists records past their period for a Director to approve destruction. Nothing is destroyed automatically. | L |
| RET-3 | Destruction removes the record and its files permanently, purges copies of its content from the change log (AUD-7), and leaves an audit entry saying what kind of record was destroyed, when and by whom, without its content. | L |
| RET-4 | Legal hold on a record stops destruction, including of its documents. A closed case is also held automatically while its subject or any participant is a PEP (PEP-1), and while any case related to it (LINK-4) is open; when that ends, the retention review picks it up if its period has passed. | L |
| RET-5 | Destroying a record destroys the documents linked only to records being destroyed. A document still linked to a record that is kept stays, and the retention review shows which documents stay and why. | L |
| RET-6 | Destroyed data remains in backups until they age out. The backup retention period (REL-4) is stated in the retention policy, so "destroyed" has a known end date. Copies already downloaded to devices can't be recalled, which is why Download is a separate permission (DOC-3). | L |
| RET-7 | **Open cases are never destroyed or de-identified.** The server refuses it, whatever the retention settings say. A closed case's retention period counts from its closing date; reopening the case stops the clock, and closing it again starts it over. | L |
| RET-8 | **Reduce to statistics**: closed cases are always reduced to statistics, never simply destroyed; for other kinds of record the policy chooses destroy (RET-3) or reduce to statistics. Reducing a closed case keeps a statistics-only record and destroys everything else as in RET-3: people (unless still linked to a record that is kept), names, contact details, narratives, notes, activities' text, tips, background findings and documents. The statistics record keeps only: year and month opened and closed, opening and closing category, tags, adult or minor, age band of the subject when missing, closure reason and outcome, how long the case was open, counts of activities, tips, referrals and volunteer hours by type, and the services provided. No case number, exact dates, places or free text. | L |
| RET-9 | Reports (RPT) count statistics records together with live records, so totals and multi-year trends don't change when old cases are de-identified. Small-count suppression (RPT-5) applies to them too. | L |

Decided by MCM:

1. Closed cases are reduced to statistics (RET-8), not destroyed outright.
2. Each closing category has its own period; the default is 20 years after closing (RET-1).
3. Other kinds of record each have their own period and action (RET-1).
4. A closed case linked to a PEP or to an open related case is held until that ends (RET-4).
## 5. Non-functional requirements

### 5.1 No AI (non-negotiable)

| ID | Requirement |
|---|---|
| AI-1 | The application contains no AI features: no summarizing, transcription, classification, extraction, suggestions or generated text, and no calls to any AI service. |
| AI-2 | Client data is never sent to an AI service by the application, its hosting, its logs, its backups or its maintainers' tools. |
| AI-3 | The system is hosted outside Microsoft 365's data stores, so Copilot, Microsoft Search and agent features cannot index or read it. Sign-in providers (Microsoft, Google, Apple) only confirm who someone is; no case data goes to them. |
| AI-4 | Development and testing use synthetic data only. Real data never goes into the code repository, issues, test fixtures, screenshots, or AI-assisted development sessions. |
| AI-5 | Production support (bug fixing) is done without exposing real data to AI tools: logs contain no client data, and problems are reproduced with synthetic data. |

### 5.2 Security

| ID | Requirement |
|---|---|
| SEC-1 | Named individual accounts only. **Multi-factor authentication is required, and the app enforces it itself**, because it can't tell whether a personal Microsoft, Google or Apple account uses MFA: after signing in with their provider, a user confirms with a passkey registered in the app (Face ID, a fingerprint, Windows Hello or a security key), or with a code from an authenticator app. They register one the first time they sign in after approval; the Administrator can reset it. **Exception**: someone who signs in with an account in MCM's own Microsoft 365 organization skips this step, because MCM's Microsoft 365 already requires MFA for those accounts. The app recognizes them by MCM's Microsoft 365 organization id in the sign-in, never by an email address ending in MCM's domain (a Google or Apple account can be created with any email address). The exception is a setting, on by default, to be turned off if MCM ever stops requiring MFA in Microsoft 365. |
| SEC-2 | Least privilege by role, case-level access (CASE-8) and source-protected tips (TIP-2), enforced on the server for every read, search, report and export, and covered by automated tests. |
| SEC-3 | Production is reachable over HTTPS from personal devices; every page and file requires sign-in by an approved user (ADM-5 to ADM-8). The POC is reachable only on a private network. |
| SEC-4 | TLS everywhere. Data encrypted at rest (database storage and backups). |
| SEC-5 | Sessions end after inactivity (default 30 minutes) and on sign-out. |
| SEC-6 | No third-party scripts, fonts, CDNs, analytics or telemetry; everything the browser loads is served by the application. Server telemetry goes only to a collector MCM runs (plan.md section 4). |
| SEC-7 | No client data stored on devices by the application: no offline mode, no local storage, and pages and files sent with no-store caching headers. |
| SEC-8 | Logs contain record IDs, never names, narratives or file contents. |
| SEC-9 | Dependencies kept up to date; security updates applied within 30 days. |
| SEC-10 | **Personal devices.** Because MCM cannot manage volunteers' devices, files are viewed in the browser by default and saved to a device only with the Download permission (DOC-3); a short written device policy (screen lock, up-to-date OS, no shared accounts) is part of onboarding. |

### 5.3 Audit

| ID | Requirement |
|---|---|
There are two audit logs: a **change log** of every write, kept by the database itself, and an
**access log** of what people looked at, kept by the application.

| ID | Requirement |
|---|---|
| AUD-1 | **Change log**: every insert, update and delete on every table is recorded by the database itself, whatever made the change (the application, a migration, or a manual fix): when, which user (or which database login, for changes made outside the application), which table and record, the operation, and the values before and after. |
| AUD-2 | **Access log**: the application records each time a user opens a person, inquiry, case, tip or task; views or downloads a file; searches (the criteria and the records shown); runs a report or export; signs in or out, or their session times out; or is denied access to something. Each entry says which case (if any) the thing belongs to, so case access can be reported (AUD-9). |
| AUD-3 | Both logs are append-only. The application's database login cannot change or delete audit entries; only the database's own audit functions can write the change log. Each entry carries a hash of the one before it, so a removed or altered entry can be detected. |
| AUD-4 | Directors and Administrators can search both logs by user, record, action and date. |
| AUD-5 | Quarterly access review: a report of who has which role and case assignments, and when they last signed in. |
| AUD-6 | **Record history**: every record has a History view showing each change in plain language (field, old value, new value, who, when). Directors can also see who has viewed a case or person, and when. |
| AUD-7 | Audit entries are kept at least as long as the records they describe. When a record is destroyed under a retention policy (RET-3), the copies of its content in the change log are purged too, leaving only an entry saying what kind of record was destroyed, when and by whom. |
| AUD-8 | Audit data stays in the database: it never goes to application logs, and leaves the system only through an audited export by a Director. |
| AUD-9 | **Case access report** (Directors): for one case, everyone who viewed it or did anything with it, and when, in date order. It combines both logs: opening the case or anything in it (activities, tips, documents, tasks, participants), changes, file views and downloads, tips attached, appearances in the intake team's case lookup (CASE-11), exports, and denied access attempts. Filter by date range and user. The same report is available for a person, an inquiry and a tip. |
| AUD-10 | **Sign-in history**: every sign-in, sign-out and session timeout is recorded with the user, time, sign-in provider and browser/device type, as are sign-ins by accounts without access, access requests, wrong access codes and declined requests. Directors see a report per user and for all users (who signed in when, last sign-in, how long sessions lasted). The application keeps this itself, because users sign in with their own accounts and the providers' logs aren't MCM's. |

### 5.4 Reliability and recovery

| ID | Requirement |
|---|---|
| REL-1 | Continuous database backups to encrypted storage at a different location; at most 15 minutes of data loss (RPO). |
| REL-2 | Restore within one business day (RTO). A restore is tested at least every quarter, and before go-live. |
| REL-3 | Planned maintenance outside the hours volunteers usually work; no uptime guarantee beyond that. |
| REL-4 | Backups are kept for a set period (proposed: 90 days) and then deleted, so data destroyed under a retention policy is gone from backups after that period (RET-6). |

### 5.5 Usability

| ID | Requirement |
|---|---|
| USE-1 | Works in current browsers on phones, tablets and computers (responsive layout); phones are a first-class target, not an afterthought. |
| USE-2 | A volunteer can log an inquiry with no training beyond a short walk-through. |
| USE-3 | Plain language throughout; no jargon codes on screen. English-only interface. |
| USE-4 | Accessible: keyboard use, screen-reader labels, sufficient contrast (WCAG 2.1 AA as the target). |
| USE-5 | MCM's colors (the KidsIdKit palette) so it is recognizably MCM's. |

### 5.6 Maintainability, portability and handover

| ID | Requirement |
|---|---|
| MNT-1 | A mainstream, well-documented technology stack that another .NET developer could take over (see plan.md). |
| MNT-2 | Automated tests for business rules and permissions; tests run on every change. |
| MNT-3 | Runbooks for: deploy and upgrade, back up, restore, add or remove a user, assign roles, rotate secrets, renew certificates, respond to a suspected breach, move to another host. Written for a volunteer who has never seen the system. |
| MNT-4 | **Runs anywhere**: one stateless container plus PostgreSQL, deployable on Kubernetes, Docker Compose, Azure, or another cloud, with documented and tested instructions for at least Kubernetes, Docker Compose and Azure. |
| MNT-5 | Handover documentation: architecture overview, developer setup, how to add a field end to end, and where every secret lives. |
| MNT-6 | MCM owns the code, the hosting accounts and the data. The repository moves to MCM's GitHub organization before go-live. |

## 6. Out of scope

- AI features of any kind (section 5.1).
- A public portal for families or the public, and integration with KidsIdKit's app.
- Integration with law-enforcement, NCIC, NCMEC or NamUs systems (we record their reference numbers only).
- Automatic email or phone integration (capture is manual, DOC-7).
- Donor, volunteer scheduling and fundraising management (the team directory, TEAM-1, is only
  for finding people and languages).
- Offline or native mobile apps.
- A translated (non-English) interface.
- Large-scale use: designed and tested for about 10 users.
