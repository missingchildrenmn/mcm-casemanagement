# Runbooks

Written for a volunteer who has never seen the system (MNT-3). Pick the one for where the app
runs:

- [Docker Compose on one host](compose.md): deploy, upgrade, check the backups, restore, test a
  restore every quarter, rotate secrets, certificates, move to another host.
- [Kubernetes (Helm)](kubernetes.md): the same, for a cluster with CloudNativePG (lhotkalake
  for the POC).
- [Azure](azure.md): the same, on Azure Container Apps and Azure Database for PostgreSQL.
- [Sign-in providers](sign-in-providers.md): registering the app with Microsoft, Google and
  Apple, the settings, and rotating their secrets.
- [Reminder emails](mail.md): sending from MCM's Microsoft 365 (OAuth) or another provider, and
  what to check when emails don't arrive.
- [Malware scanning](malware-scanning.md): the optional ClamAV scanner (off by default), how to turn it on, what
  users see when it is down, and how to check it.
- [Logs and telemetry](telemetry.md): where the app's logs go (30 days), reading them, and
  sending traces and metrics to a collector MCM runs.
- [Feedback from testing](feedback-triage.md): the Feedback button on test databases, what it
  records, and the triage agent's login that reads it and writes back issue links and replies.
- [Respond to a suspected breach](breach-response.md): who does what, containing a lost
  device, a misused account, a leaked secret or a compromised host, the audit reports that show
  what happened, and deciding who must be told.
- Users and access: the Administrator makes an access code (Access codes), gives it to the
  person, and approves their request (Access requests); roles, permissions and accounts are on
  each user's page (Users). Every access change alerts the Directors.

Rules for every runbook: never copy production data to a laptop or a test system that is not
deleted afterwards; logs hold record IDs only and can be shared with a helper; keep every
secret in MCM's password manager.
