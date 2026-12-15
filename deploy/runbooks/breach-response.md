# Runbook: respond to a suspected breach

For a volunteer who has never seen the system (MNT-3). A breach is anyone seeing, copying or
changing MCM's records who shouldn't: a lost or stolen device, an account someone else is
using, a volunteer who looked at cases they had no reason to see, a leaked password or key, or
a host that may have been broken into.

Work through the steps in order. **Contain first, investigate second**: shutting a door that
turns out to have been closed costs little.

## Contents

- [Who does what](#who-does-what)
- [1. Start an incident note](#1-start-an-incident-note)
- [2. Contain](#2-contain)
- [3. Find out what happened](#3-find-out-what-happened)
- [4. Recover](#4-recover)
- [5. Decide who must be told](#5-decide-who-must-be-told)
- [6. Afterwards](#6-afterwards)
- [Rules during an incident](#rules-during-an-incident)

## Who does what

| Who | Does |
|---|---|
| Whoever notices | Tells a Director straight away, by phone if they can. Doesn't try to investigate alone. |
| A Director | Leads the response, decides what to contain, reads the audit reports, decides who is told. |
| The Administrator | Disables users and removes sign-in accounts in the app. |
| The person who runs the host | Rotates secrets, checks the host, restores if needed (the runbook for the host: [Compose](compose.md), [Kubernetes](kubernetes.md), [Azure](azure.md)). |

If the person under suspicion is one of these, someone else takes their part, and the
suspected person's access is the first thing contained.

## 1. Start an incident note

Keep a dated note in MCM's own private storage (not in the app, not in GitHub, not in email to
personal accounts): what was noticed, when, by whom, and every step taken, with the time.
Refer to records by their **number or ID only** (case 2026-014, person ID ...), never by name
or details, so the note itself doesn't spread client data.

## 2. Contain

Pick what fits; several may.

| Suspicion | Do this |
|---|---|
| **A volunteer's device was lost or stolen**, or their account may be used by someone else | The Administrator opens **Users**, opens the person, unticks **Can sign in** and saves. From then on every page and every open screen of theirs is refused, on every device, within a minute (ADM-8). Then ask them to change the password of their Microsoft, Google or Apple account and sign that account out of the lost device from the provider's own security page. If their authenticator app was on the lost device, **Reset second step…** on their user page so they set it up again. Tick **Can sign in** again only when that's done, and **no sooner than an hour** after unticking it: a session that was open stays usable for up to 30 minutes after its last use, and is refused only while the user can't sign in. |
| **One of their sign-in accounts is compromised**, but not the person | On their user page, remove that account under **Sign-in accounts** and save. Their other accounts keep working. |
| **A volunteer misused their access** (looked at cases they had no reason to see, downloaded files) | Untick **Can sign in** on their user page. Removing roles or the Download or Export permission is enough when the misuse was narrower. Case assignments are on each case. |
| **Many accounts, or you can't tell which** | Untick **Can sign in** for everyone except the Director and Administrator leading the response. Re-enable people one by one once they have changed their provider passwords, no sooner than an hour after disabling them. |
| **A sign-in provider or mail secret may have leaked** (pasted into a chat, committed to a repository, on a laptop that was lost) | Rotate it ([sign-in-providers.md](sign-in-providers.md), [mail.md](mail.md)), then any secret that was stored next to it. A provider secret alone doesn't let anyone into the app: they would still need a user's own account and second step. |
| **A database password may have leaked** | Rotate it with the host's runbook, section "Rotate secrets" ([Compose](compose.md#rotate-secrets), [Kubernetes](kubernetes.md#rotate-secrets), [Azure](azure.md#rotate-secrets)). If the database could have been reached with it (it is never open to the internet on Compose or Kubernetes; on Azure it depends on the network choice), treat it as **a copy of the database**, below. |
| **A backup storage key may have leaked** | Rotate the key ("Rotate secrets" in the host's runbook). On **Kubernetes** the backups are encrypted only by the storage provider, so the key alone was enough to read them. On **Compose** the key also needed the backup passphrase (`MCM_BACKUP_CIPHER_PASS`); if that leaked too, change it as well (a new backup folder, [compose.md](compose.md#rotate-secrets)). Look at the storage provider's access logs for the bucket: if the backups could have been read and you can't rule it out, treat it as **a copy of the database**, below. The app's own audit reports can't show this. |
| **Someone may have a copy of the database or a backup** (from any of the rows above, or a host compromise) | Everything in it is exposed: carry that into step 5. It also holds the keys that sign people's sessions and protect their authenticator apps, so make new ones, as in [New sign-in keys](#new-sign-in-keys) below, after rotating the database passwords. |
| **The host itself may be compromised** (unknown processes, changed files, a provider's warning) | Don't wipe it yet: take a snapshot of its disks if the provider allows it, so it can be examined later. Stop the app (`docker compose stop app`, `kubectl -n mcm scale deploy/mcm --replicas=0`, or deactivate the Azure revision). Build a new host as in [Rebuild on a new host](#rebuild-on-a-new-host) below. Treat it as **a copy of the database** too. |
| **The host itself may be compromised** (unknown processes, changed files, a provider's warning) | Don't wipe it yet: take a snapshot of its disks if the provider allows it, so it can be examined later. Stop the app (`docker compose stop app`, `kubectl -n mcm scale deploy/mcm --replicas=0`, or deactivate the Azure revision). Build a **new host** from the latest backup taken before the suspected break-in ("Move to another host" and "Restore" in the host's runbook), with **every secret rotated**: database passwords, storage keys, provider and mail secrets. Never reuse a secret the old host held. |

To lock people out, untick **Can sign in**. Making new sign-in keys (below) is only for when the
old ones may have been copied: it also stops every authenticator app from working.

### Rebuild on a new host

The old backups are still the way back, so the old backup secrets are used once, to read them,
and replaced straight after:

1. Make the new host and restore onto it with the host's runbook ("Move to another host" in
   [compose.md](compose.md) and [azure.md](azure.md), "Move to another cluster" in
   [kubernetes.md](kubernetes.md)), using the **old** backup storage key and, on Compose, the old
   backup passphrase. Restore to a moment **before** the suspected break-in. Don't start the app
   for users yet.
2. The restored database still has the old passwords. Rotate every database password (the
   superuser or admin, `mcm_owner`, `mcm_app`) as in "Rotate secrets", and change them where the
   new host reads them.
3. Give the backups a new storage key, and on Compose a new passphrase and folder ("Rotate
   secrets"), so nothing the old host held can read or write the new backups.
4. Rotate the sign-in provider and mail secrets.
5. Make [new sign-in keys](#new-sign-in-keys), then start the app.

### New sign-in keys

ASP.NET keeps the keys that sign people's sessions, and that encrypt each authenticator app's
secret, in the `mcm.data_protection_key` table. Anyone with a copy of the database or a backup has
them, and with them could make a session for any user and read their authenticator codes. New keys
end every session, and every authenticator app stops working until it is set up again; passkeys
keep working (only their public half is stored).

1. Note who signs in with an authenticator app: on **Users**, each user's page shows their second
   step. Make sure the Administrator can still get in: with a passkey, with an MCM Microsoft 365
   account (when MCM's accounts skip the second step), or with step 4.
2. Stop the app.
3. Connect to the database as in the host's runbook ("Rotate secrets") and run:

   ```sql
   SET ROLE mcm_owner;
   DELETE FROM mcm.data_protection_key;
   ```

4. Only if the Administrator has no passkey and no MCM account: open their second step for a new
   set-up, in the same session (their user ID is in the address of their user page):

   ```sql
   UPDATE mcm.app_user SET second_factor_setup_open = true WHERE id = '<their user ID>';
   DELETE FROM mcm.user_credential WHERE user_id = '<their user ID>';
   ```

   They then sign in straight away and set up a new authenticator app or passkey.
5. Start the app. It makes a new key the first time it needs one.
6. The Administrator signs in and uses **Reset second step…** for every other user who had an
   authenticator app, and tells them to set it up again at their next sign-in. Each reset alerts
   the Directors, as it should.

## 3. Find out what happened

The app records every change and every read, in logs the app itself can't alter (AUD-1 to
AUD-3). Directors use:

| Question | Where |
|---|---|
| Have the logs been tampered with? Check this **first**. | **Audit check** in the menu (Directors and the Administrator). It verifies the hash chain of both logs. If it reports a break, the logs from that entry on can't be trusted, which is itself a finding: write down the entry number and tell whoever runs the host. A pass proves only that nobody altered them **through the app** or with the app's login. Someone with the database owner or superuser password, or the host, could rewrite entries and the chain together; for those incidents, see [Checking the logs against a backup](#checking-the-logs-against-a-backup). |
| When and from what did the person sign in? | **Sign-ins** in the menu (Directors): every sign-in, sign-out and timeout, with the provider and browser or device type, plus sign-ins by accounts without access and wrong access codes (AUD-10). |
| What did they open, search, download or export? | **Audit search** (Directors and the Administrator), filtered by the user and the dates (AUD-4). Downloads, exports and denied attempts are all there. |
| Who looked at a particular case or person? | **Access report** in the History panel of the case, person or inquiry (Directors; AUD-9). |
| What did they change? | Audit search on the change log; each record's **History** shows the changes in plain words (AUD-6). |
| Who could see what, and who changed access? | **Access review** for the period (Directors; AUD-5): roles, permissions, case assignments and every access change. |

Write the findings in the incident note as record numbers and counts ("opened 3 cases it was
not assigned to: 2026-011, -014, -019; downloaded 2 files"), not their contents.

### Checking the logs against a backup

When the database owner or superuser password, or the host, may have been in someone else's
hands, restore a backup from **before** the suspected break-in onto a test system, exactly as in
"Test a restore" in the host's runbook (which also says how to delete it afterwards). Run on both
the test system and production, with the break-in time:

```sql
SELECT count(*), max(id) FROM audit.change_log WHERE at < '<time>';
SELECT count(*), max(id) FROM audit.access_log WHERE at < '<time>';
```

Different results mean entries from before the break-in were removed or added in production; the
test system's entries are the ones to trust for that period. On Compose, if the backup storage key
and passphrase were on the compromised host, the backups could have been changed too: the
provider's access logs and object versions show whether they were.

### Logs and helpers

For a host compromise, the app's logs (container output) hold record IDs only, never names or
case details (SEC-8), so they can be given to a technical helper. The **database and the
backups can't**: never copy them to a laptop or a helper's machine (see the rules below).

## 4. Recover

- **Records changed or deleted by someone who shouldn't have:** every old value is in the
  change log, and each record's History shows it. Put the values back by editing the record;
  the fix is recorded like any change. For a large-scale loss, restore to the moment before it
  (host runbook, "Restore"), which loses everything entered after that moment: weigh that
  first, and write down what has to be re-entered.
- **Re-enable people** once their provider passwords are changed and their devices are known
  to be safe. Hand out a new access code (**Access codes**) for anyone whose account was removed.
- After a host rebuild: check sign-in, open a case, upload a file, and run **Audit check**.

## 5. Decide who must be told

The Director decides, with MCM's board and **MCM's lawyer**; this runbook doesn't decide it.
Things to put in front of them:

- What was seen or taken, about whom (counts and record numbers from step 3), and whether it
  was read only or copied off the system (downloads and exports are logged).
- Minnesota has a breach-notification law (Minnesota Statutes section 325E.61) covering certain
  personal information, such as names with Social Security, driver's license or financial
  account numbers. Uploaded documents can hold those. Whether it applies, and to whom MCM must
  write, is the lawyer's call.
- Separately from the law: the people in the records may be at risk (a missing child's family,
  a source of a tip, someone marked do-not-disclose). The Director considers warning them, or
  the agency working the case, even where the law doesn't require it.
- Any agency, funder or partner agreement that requires MCM to report incidents.

## 6. Afterwards

- Run the **Access review** and check every user's roles and assignments still make sense.
- Write up the incident (dates, cause, what was done, what changes) in MCM's private storage.
- Fix the cause: a rule in the [device policy](../../docs/device-policy.md), a setting, a missing
  feature (open a GitHub issue that describes it with **no client data**), or training.
- If a secret leaked through a tool or a habit, change the habit, not just the secret.

## Rules during an incident

- Never copy the database, a backup or downloaded files to a personal device, a helper's
  machine or an AI tool to investigate. The audit reports inside the app answer the questions
  above; production problems are reproduced with synthetic data (AI-2, AI-5).
- Don't discuss client details in chat, email or GitHub. Use record numbers.
- Don't delete or "clean up" anything until the investigation is finished; the audit logs can't
  be changed by the app, and nothing else should be either.
- Every new secret goes into MCM's password manager first.
