# Runbooks

Written for a volunteer who has never seen the system (MNT-3). Pick the one for where the app
runs:

- [Docker Compose on one host](compose.md): deploy, upgrade, check the backups, restore, test a
  restore every quarter, rotate secrets, certificates, move to another host.
- [Kubernetes (Helm)](kubernetes.md): the same, for a cluster with CloudNativePG (lhotkalake
  for the POC).

Still to come, with the stages that build what they describe:

- Add or remove a user, and assign roles (stage 7, with real sign-in).
- Respond to a suspected breach.
- Azure deployment.

Rules for every runbook: never copy production data to a laptop or a test system that is not
deleted afterwards; logs hold record IDs only and can be shared with a helper; keep every
secret in MCM's password manager.
