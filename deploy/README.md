# Deployment

The app is one stateless container plus PostgreSQL 18 (plan.md section 6, MNT-4). Everything it
keeps, including files and data-protection keys, is in the database, so backing up the
database backs up everything.

| Folder | What |
|---|---|
| `compose/` | Local development only: PostgreSQL and the app on localhost, development sign-in. |
| `compose-prod/` | Single-host deployment with Docker Compose: Caddy (automatic TLS), the app, PostgreSQL with pgBackRest (continuous, client-side encrypted backups to offsite S3 storage), and a backup service. |
| `azure/` | `containerapp.yaml`: the app as an Azure container app (the malware scanner next to it is optional and off), for the [Azure runbook](runbooks/azure.md). |
| `helm/` | Kubernetes: the `mcm-casemanager` chart (the app, a CloudNativePG cluster, Barman Cloud backups to offsite S3 storage, ingress, network policies) and `values-lhotkalake.yaml` for the tailnet-only POC. |
| `db/` | `bootstrap.sql`: the database roles and settings, used by both Compose files. The Helm chart does the same in the cluster's bootstrap SQL. `bootstrap-managed.sql`: the same for a managed server without a superuser (Azure Database for PostgreSQL), which keeps the environment in a table instead of a database setting. |
| `runbooks/` | Step-by-step operations for volunteers: deploy, upgrade, back up, restore, test a restore, rotate secrets, certificates, move, respond to a suspected breach. |
| `test/` | `compose-restore-test.sh`: builds the Compose deployment, fills it with synthetic data, deletes the database and restores it from the backups (with WAL replay), and checks counts and the audit chains. |

Backups, by target:

| | Docker Compose | Kubernetes |
|---|---|---|
| Tool | pgBackRest (from the PostgreSQL apt repository; tested with 2.60) | CloudNativePG + Barman Cloud plugin |
| Continuous WAL archiving | yes, at least every 5 minutes while anything changes (REL-1) | same |
| Base backups | full weekly, differential daily | daily |
| Encryption | AES-256 on the host before upload, plus the provider's at-rest encryption | the provider's server-side encryption (SSE) |
| Retention (REL-4) | 90 days | 90 days |
| Restore (REL-2) | `compose-prod/restore.sh`, tested by `test/compose-restore-test.sh` | the chart's `restore` values |

On Azure (Container Apps + Azure Database for PostgreSQL, [runbook](runbooks/azure.md)), Azure
backs up the database itself: point-in-time restore for 35 days with geo-redundant storage (a
few minutes of changes at risk at most; up to about an hour if the whole region is lost), and weekly backups kept 90 days in an Azure Backup
vault. Nothing ties the app to a host.
