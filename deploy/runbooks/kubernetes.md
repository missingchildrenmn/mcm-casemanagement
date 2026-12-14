# Runbook: Kubernetes (Helm)

For a volunteer who knows `kubectl` and `helm` but has never seen this system. The POC runs this
way on lhotkalake, reachable only on the tailnet. Requirements covered: REL-1, REL-2, REL-4,
SEC-3, SEC-4, MNT-3, MNT-4.

What the chart (`deploy/helm/mcm-casemanager`) creates, in one namespace:

| Resource | What it does |
|---|---|
| Deployment + Service `<release>` | The app, one pod, stateless. Applies migrations when it starts. |
| Ingress `<release>` | With class `tailscale`: `https://mcm.<tailnet>.ts.net`, tailnet only. |
| CloudNativePG `Cluster` `<release>-db` | PostgreSQL 18 with TLS, on persistent volumes. Archives WAL to the object store at least every 5 minutes while anything changes. |
| `ObjectStore` `<release>-backups` | The offsite bucket and the 90-day retention (REL-4). |
| `ScheduledBackup` `<release>-db-daily` | A base backup every day at 03:00 UTC, and one right after install. |
| NetworkPolicies | Only the ingress reaches the app; only the app, the database's own pods and the operator reach the database. |

Backups are encrypted at rest by the object store (server-side encryption, `AES256` by
default) and travel over TLS. Unlike the Compose deployment, Barman Cloud cannot encrypt on the
client: choose a provider that encrypts at rest and keep its keys and bucket access separate
from the cluster's admins where possible.

## Contents

- [Prerequisites (once per cluster)](#prerequisites-once-per-cluster)
- [Deploy](#deploy)
- [Upgrade](#upgrade)
- [Check the backups](#check-the-backups)
- [Restore](#restore)
- [Test a restore (every quarter)](#test-a-restore-every-quarter)
- [Rotate secrets](#rotate-secrets)
- [Certificates](#certificates)
- [Move to another cluster](#move-to-another-cluster)

## Prerequisites (once per cluster)

| Component | Version | Notes |
|---|---|---|
| Kubernetes | 1.30+ | lhotkalake: k3s 1.33 |
| cert-manager | any current | lhotkalake has it |
| CloudNativePG operator | 1.30+ (tested design: 1.31) | namespace `cnpg-system` |
| Barman Cloud plugin | 0.16+ | same namespace as the operator |
| An ingress | Tailscale operator for tailnet-only; any other class for public HTTPS | lhotkalake: `tailscale` |

On lhotkalake, cluster-wide components are installed through Fleet from the
`lhotkalake-k8s` repository: add the operator and plugin there (a pull request), not by hand.
Elsewhere:

```sh
helm repo add cnpg https://cloudnative-pg.github.io/charts
helm upgrade --install cnpg cnpg/cloudnative-pg -n cnpg-system --create-namespace
helm upgrade --install plugin-barman-cloud cnpg/plugin-barman-cloud -n cnpg-system
kubectl -n cnpg-system rollout status deploy/cnpg-cloudnative-pg
kubectl -n cnpg-system rollout status deploy/plugin-barman-cloud
```

You also need S3-compatible object storage **in a different location** from the cluster, with a
bucket and a key limited to it. No object lock or retained versions: retention must really
delete (REL-4, RET-6).

## Deploy

1. Make the namespace and the secrets. Passwords: `openssl rand -base64 32`. Store every value
   in MCM's password manager.

   ```sh
   kubectl create namespace mcm
   kubectl -n mcm create secret generic mcm-db-owner --type=kubernetes.io/basic-auth \
     --from-literal=username=mcm_owner --from-literal=password='<owner password>'
   kubectl -n mcm create secret generic mcm-db-app --type=kubernetes.io/basic-auth \
     --from-literal=username=mcm_app --from-literal=password='<app password>'
   kubectl -n mcm create secret generic mcm-backup-s3 \
     --from-literal=ACCESS_KEY_ID='<key id>' --from-literal=ACCESS_SECRET_KEY='<secret>'
   ```

2. Make a values file for the cluster (lhotkalake's is `deploy/helm/values-lhotkalake.yaml`):
   the bucket, endpoint, `database.environment` (`test` for a synthetic-data POC, `production`
   for real use) and the image.
3. Install:

   ```sh
   helm upgrade --install mcm deploy/helm/mcm-casemanager -n mcm \
     -f deploy/helm/values-lhotkalake.yaml --set app.image.tag=<version>
   kubectl -n mcm get cluster mcm-db -w      # until "Cluster in healthy state"
   kubectl -n mcm rollout status deploy/mcm
   ```

4. Open `https://mcm.<tailnet>.ts.net/` from a device on the tailnet. To sign in with real
   accounts, set up the [sign-in providers](sign-in-providers.md) (`app.extraEnv`) and make
   yourself the first Administrator: run
   `kubectl -n mcm exec deploy/mcm -- dotnet Mcm.CaseManager.dll first-administrator-code "Your Name"`,
   then sign in and enter the code it prints (it works once, for one day, and only while there
   is no Administrator).
5. [Check the backups](#check-the-backups): the first base backup starts right after install.
6. Only for a synthetic-data POC (`environment: test`): fill it with the generator through a
   port-forward:

   ```sh
   kubectl -n mcm port-forward svc/mcm-db-rw 5434:5432
   dotnet run --project src/Mcm.CaseManager.SyntheticData -- \
     "Host=localhost;Port=5434;Database=mcm;Username=mcm_app;Password=<app password>;SSL Mode=Require"
   ```

## Upgrade

```sh
kubectl -n mcm apply -f - <<'EOF'
apiVersion: postgresql.cnpg.io/v1
kind: Backup
metadata:
  name: before-upgrade-<version>
spec:
  cluster:
    name: mcm-db
  method: plugin
  pluginConfiguration:
    name: barman-cloud.cloudnative-pg.io
EOF
kubectl -n mcm get backup before-upgrade-<version> -w        # until "completed"
helm upgrade mcm deploy/helm/mcm-casemanager -n mcm -f <values> --set app.image.tag=<version>
kubectl -n mcm rollout status deploy/mcm
```

The app's strategy is `Recreate`, so old and new versions never run side by side against one
migration. To go back: `helm rollback mcm -n mcm`; if a migration already ran and the old
version refuses the newer database, [restore](#restore) to before the upgrade.

Operator minor versions upgrade in place. PostgreSQL minor versions: set
`database.imageName` to the new image; the operator restarts the instances one by one.

## Check the backups

```sh
kubectl -n mcm get backups                                   # newest is "completed"
kubectl -n mcm get cluster mcm-db -o jsonpath='{.status.conditions[?(@.type=="ContinuousArchiving")].status}'   # True
kubectl -n mcm exec mcm-db-1 -c postgres -- psql -d mcm -c "SELECT last_archived_wal, last_archived_time, failed_count, last_failed_time FROM pg_stat_archiver"
```

`last_archived_time` must be recent (within minutes while people work). Check monthly and after
every upgrade. If archiving fails: `kubectl -n cnpg-system logs deploy/plugin-barman-cloud` and
the `plugin-barman-cloud` container in the database pod (`kubectl -n mcm logs mcm-db-1 -c plugin-barman-cloud`).

## Restore

The chart restores by creating the database cluster from the backups instead of empty.
Everything after the chosen moment is lost.

1. Tell the users the system is down. Note the moment to restore to, with its UTC offset.
2. If the database still runs, send its newest changes to the bucket first, so a restore to the
   newest moment loses nothing committed (skip this if it is down):

   ```sh
   kubectl -n mcm scale deploy/mcm --replicas=0
   kubectl -n mcm exec mcm-db-1 -c postgres -- psql -d mcm -c "CHECKPOINT" -c "SELECT pg_walfile_name(pg_switch_wal())"
   kubectl -n mcm exec mcm-db-1 -c postgres -- psql -d mcm -c "SELECT last_archived_wal FROM pg_stat_archiver"
   ```

   Repeat the last command until `last_archived_wal` is the file name the one before printed
   (or later). Then remove the broken release (the secrets stay, the backups stay in the bucket):

   ```sh
   helm uninstall mcm -n mcm
   kubectl -n mcm get pvc                     # wait until the database volumes are gone
   ```

3. Install again in restore mode. `restore.serverName` is the folder the backups are in (the old
   `backup.serverName`, by default `mcm-db`). The restored cluster must archive into a **new**
   folder, so also set `backup.serverName` (the chart refuses the same name):

   ```sh
   helm upgrade --install mcm deploy/helm/mcm-casemanager -n mcm -f <values> \
     --set app.image.tag=<version> \
     --set restore.enabled=true --set restore.serverName=mcm-db \
     --set backup.serverName=mcm-db-r1 \
     --set restore.targetTime="2026-12-14 15:25:00-06"     # leave out for the newest moment
   kubectl -n mcm get cluster mcm-db -w
   ```

4. Put the new names in the values file (`backup.serverName: mcm-db-r1`; keep
   `restore.enabled: true` and `restore.serverName` there too, so later `helm upgrade`s don't
   try to change how the cluster was created). Next time, restore from `mcm-db-r1` into
   `mcm-db-r2`.
5. Check: sign in, look at the latest records, and verify the audit chains (both `problem`
   columns empty):

   ```sh
   kubectl -n mcm exec mcm-db-1 -c postgres -- psql -d mcm -c "SELECT * FROM audit.verify_chain('change')" -c "SELECT * FROM audit.verify_chain('access')"
   ```

6. Write it up in MCM's incident log. Old backups in the old folder expire on their own after
   the retention period only while a cluster uses that folder: delete the old folder by hand
   once it is older than the retention period.

## Test a restore (every quarter)

REL-2. In a **separate namespace** (or cluster), install a second release in restore mode from
the production folder, with archiving to a throwaway folder, and no ingress:

```sh
kubectl create namespace mcm-restore-test
# copy the three secrets into mcm-restore-test (same commands as in Deploy, step 1)
helm install restoretest deploy/helm/mcm-casemanager -n mcm-restore-test -f <values> \
  --set app.image.tag=<version> --set ingress.enabled=false \
  --set restore.enabled=true --set restore.serverName=mcm-db \
  --set backup.serverName=restore-test-$(date +%Y%m%d)
kubectl -n mcm-restore-test get cluster restoretest-db -w
```

Then check record counts and the audit chains as in [Restore](#restore) step 5, record the date,
duration and result in MCM's restore-test log, and remove everything:
`helm uninstall restoretest -n mcm-restore-test && kubectl delete namespace mcm-restore-test`,
plus the `restore-test-*` folder in the bucket. The test namespace held real data while it ran.

## Rotate secrets

| Secret | How |
|---|---|
| `mcm-db-app` | Change the secret's `password`; the operator updates the role, then `kubectl -n mcm rollout restart deploy/mcm`. |
| `mcm-db-owner` | `kubectl -n mcm exec mcm-db-1 -c postgres -- psql -c "ALTER ROLE mcm_owner PASSWORD '<new>'"`, change the secret, restart the app. |
| `mcm-backup-s3` | New key at the provider, change the secret, check archiving, delete the old key. |

Rotate when a volunteer with access leaves, after a suspected breach, and otherwise yearly.

## Certificates

- Ingress: the Tailscale operator gets and renews the `ts.net` certificate. Other ingress
  classes: cert-manager or the ingress's own ACME support.
- Database: the operator issues and renews the server and replication certificates itself;
  the app trusts the operator's CA (`mcm-db-ca` secret) and checks the server name.

## Move to another cluster

Set up the [prerequisites](#prerequisites-once-per-cluster) and secrets on the new cluster,
take a backup on the old one, stop the old app (`kubectl -n mcm scale deploy/mcm --replicas=0`),
then [restore](#restore) on the new cluster from the same bucket (step 3), point people at the
new address, and remove the old release and its volumes.
