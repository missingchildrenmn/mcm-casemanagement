# Go-live checklist

Real client data goes into the system only after MCM decides to go live (plan.md section 5),
and only once every item below is ticked. The Director signs it off with whoever runs the
host. Keep a dated copy of the completed list, with who checked each item, in MCM's private
storage.

## Decisions MCM makes

- [ ] **Hosting** chosen and approved by the board (plan.md section 6), in an account MCM owns
  (MNT-6). If it is a shared Kubernetes cluster that also runs AI tools, the namespace is
  isolated from them and the isolation is written down and checked (plan.md section 4).
- [ ] **Azure only: network access to the database.** Either public access limited to Azure
  services (as the runbook sets up) or a virtual network with private access only
  ([azure.md](../deploy/runbooks/azure.md), step 1). Write down which, and why.
- [ ] **Azure only: losing a whole region.** Geo-restore can be up to about an hour behind,
  against REL-1's 15 minutes. MCM accepts that, or adds a read replica in the second region
  (azure.md step 1). Write down which.
- [ ] **Case closure approval** on or off (plan.md section 8; it is a setting).
- [ ] **Retention.** Until MCM adopts a retention policy, records are kept indefinitely; backups
  are kept for 90 days (REL-4, RET-6). The privacy notice or policy MCM gives clients says so.
- [ ] **Product name** confirmed (plan.md section 8).
- [ ] **Malware scanning** on or off (DOC-5): it is off by default, because the scanner needs
  about 2 GB of memory (roughly 80 USD a month on Azure; on a Docker Compose host, a larger
  machine). Off, programs and scripts are still refused, and every file is marked "not checked
  for malware".

## Accounts and secrets

- [ ] The repository is in MCM's GitHub organization, with at least two MCM people as owners
  (MNT-6).
- [ ] Every secret in the [handover's list](handover.md#where-every-secret-lives) is in MCM's
  password manager, and at least two MCM people can open it.
- [ ] The hosting account, DNS, domain registrar and Apple Developer account (if Apple sign-in
  is used) belong to MCM, with two people able to sign in to each.
- [ ] Sign-in providers registered under MCM's accounts, with production addresses only
  ([sign-in-providers.md](../deploy/runbooks/sign-in-providers.md)). Development and pilot
  registrations are not reused.
- [ ] No production secret was ever pasted into an AI-assisted tool or session, a chat or a
  repository. Any that was has been rotated.

## The production system

- [ ] Deployed with the runbook for the chosen host, from a tagged release image.
- [ ] The database is marked `production` when it is created (`MCM_ENVIRONMENT` in Compose,
  `database.environment` in the Helm values, `environment` in the Azure bootstrap step): the synthetic-data banner is
  gone, and the development sign-in page and synthetic data generator refuse to run.
- [ ] A **new, empty database**: nothing copied from the demo, the pilot or any test system.
- [ ] HTTPS with a valid certificate on MCM's own domain; certificate renewal notices go to a
  shared MCM mailbox.
- [ ] `/healthz` and `/readyz` answer. If malware scanning is on, the scanner is ready and an
  upload of the EICAR test file is refused
  ([malware-scanning.md](../deploy/runbooks/malware-scanning.md)).
- [ ] Reminder emails arrive, and contain no client details ([mail.md](../deploy/runbooks/mail.md)).
- [ ] Network: only the reverse proxy or ingress reaches the app, only the app reaches the
  database, and the app reaches out only to the sign-in providers, mail, backup storage and (if set) MCM's own
  telemetry collector
  (plan.md section 4).
- [ ] **Logs** are kept 30 days where the host collects them (Azure: the Log Analytics workspace),
  and `OTEL_EXPORTER_OTLP_ENDPOINT` is either unset or points at a collector MCM runs, never a vendor's
  service ([telemetry.md](../deploy/runbooks/telemetry.md)).
- [ ] **Audit check** passes on the empty system.

## Backups and restore

- [ ] Backups run, offsite and encrypted, and the host's "Check the backups" section passes.
- [ ] **A restore has been tested on this production setup before go-live** (REL-2), following
  the host's "Test a restore" section, and the test system deleted afterwards. Date and result
  written down.
- [ ] The next quarterly restore test is in someone's calendar.

## People

- [ ] The first Administrator was created with the `first-administrator-code` command, and
  every user since came in through an access code and an approved request (ADM-5 to ADM-7).
- [ ] At least two Directors, and at least one Director with the Export permission who is not
  the only Administrator.
- [ ] Every user has set up the second step at sign-in (SEC-1), or signs in with an MCM
  Microsoft 365 account.
- [ ] Every user has read and agreed to the [device policy](device-policy.md) (SEC-10). Who has
  the Download permission, and why, is written down.
- [ ] Users have been shown how to report a lost device or a suspected breach, and the Directors
  have read [breach-response.md](../deploy/runbooks/breach-response.md).
- [ ] The pilot (stage 12) is finished and its usability fixes released.

## Running it

- [ ] Someone named runs the host, with a second person who has walked through the runbooks.
- [ ] A schedule: security updates within 30 days (SEC-9), quarterly restore test (REL-2),
  quarterly access review (AUD-5), yearly secret rotation.
- [ ] Planned maintenance windows agreed with the volunteers (REL-3).
