# Runbook: Azure (Container Apps and Azure Database for PostgreSQL)

For a volunteer who has never seen the system. Requirements covered: MNT-3, MNT-4, REL-1,
REL-2, REL-4, SEC-3, SEC-4.

> **Status:** run end to end on 14 December 2026 (the MNT-4 test, in a throwaway resource group
> with synthetic data): deploy, first Administrator, upgrade, test a restore, point-in-time
> restore, rotate the database passwords, the backup vault with a first backup, and turning
> the malware scanner off and on. Not run: the custom domain (step 6), sign-in providers and
> mail (none were set up), and a restore from the vault. Note anything that doesn't match and
> fix this page.

What runs:

| Azure resource | What it does |
|---|---|
| Azure Database for PostgreSQL flexible server (PostgreSQL 18) | The database: every record, file and setting. Azure backs it up, with a copy in a second region (point-in-time restore, 35 days). |
| Azure Backup vault | Keeps weekly database backups for 90 days (REL-4). |
| Container registry | Holds the app's container image. |
| Log Analytics workspace | Keeps the app's logs for 30 days ([logs and telemetry](telemetry.md)). |
| Container Apps environment and the container app `mcm` | Runs the app (one replica, always on). Azure gives it HTTPS and a certificate. The ClamAV malware scanner can run next to it in the same app; it is optional and off ([malware scanning](malware-scanning.md)). |

Everything the app keeps is in the database, so the database's backups are the system's
backups. MCM owns the Azure subscription (MNT-6).

## Contents

- [Before you start](#before-you-start)
- [Deploy](#deploy)
- [Upgrade](#upgrade)
- [Check the backups](#check-the-backups)
- [Restore](#restore)
- [Test a restore (every quarter)](#test-a-restore-every-quarter)
- [Rotate secrets](#rotate-secrets)
- [Certificates](#certificates)
- [Move to another host](#move-to-another-host)

## Before you start

- An Azure subscription MCM owns, and an account with Owner (or Contributor plus User Access
  Administrator) on it.
- Azure Cloud Shell (bash) in the portal: it has the Azure CLI, `psql`, `envsubst` and `git`.
  Run `az extension add --name containerapp --upgrade` once.
- A checkout of this repository in Cloud Shell (`git clone`), and `cd` into it.
- MCM's password manager open: every secret made below goes there at once.
- The domain name the app will use (for example `cases.example.org`) and access to its DNS.
- The sign-in provider registrations ([sign-in providers](sign-in-providers.md)) and the mail
  settings ([mail](mail.md)), with the domain's addresses.

**Secrets never go on a command line**, where Cloud Shell's history file (kept in a storage
account) would keep them: always `read -rs NAME` (type or paste the value, then Enter; nothing
shows), then use `"$NAME"`. A secret containing `"` or `\` won't work in the app's definition:
make a new one without.

Names used below; change them if MCM prefers others, and keep them for every later command
(set them again in a new Cloud Shell session):

```sh
RG=mcm-rg                 # resource group
LOC=centralus             # Azure region (one with a paired region, for geo-redundant backups)
PG=mcm-pg-<something>     # database server name (unique across Azure)
ACR=mcmacr<something>     # registry name (unique across Azure, letters and digits only)
ENV=mcm-env               # Container Apps environment
APP=mcm                   # container app
VAULT=mcm-vault           # backup vault (step 8)
LOGS=mcm-logs             # Log Analytics workspace: the app's logs, 30 days
DOMAIN=cases.example.org  # the app's address
```

## Deploy

### 1. Resource group and database server

Decide the network access first (below the command): it is fixed when the server is made.

```sh
az group create -n $RG -l $LOC

# Make the admin password with `openssl rand -base64 32` and store it now.
read -rs PG_ADMIN_PASSWORD
az postgres flexible-server create -g $RG -n $PG -l $LOC \
  --version 18 --tier Burstable --sku-name Standard_B1ms --storage-size 32 \
  --admin-user mcmadmin --admin-password "$PG_ADMIN_PASSWORD" \
  --backup-retention 35 --geo-redundant-backup Enabled --public-access Enabled

# The two extensions the first migration creates.
az postgres flexible-server parameter set -g $RG -s $PG -n azure.extensions --value PG_TRGM,UNACCENT
```

Burstable B1ms (1 vCPU, 2 GiB) is enough for 1–10 users. `--backup-retention 35` is the most
Azure keeps for point-in-time restore; the vault (step 8) covers the rest of the 90 days.
**`--geo-redundant-backup` can only be chosen now**, when the server is made: it keeps the
backups in a second region too, so losing a region doesn't lose them. Within the region, at
most a few minutes of changes are at risk (REL-1 allows 15). If the **whole region** is lost,
the copy in the other region can be up to about an hour behind (Azure's figure for geo-restore):
a gap against REL-1 that MCM accepts or closes with a read replica in the second region (more
cost). Note the decision in the go-live checklist.

**Network access.** The simplest setup lets services running in Azure reach the server, with
TLS required and strong passwords:

```sh
az postgres flexible-server firewall-rule create -g $RG -s $PG -n allow-azure \
  --start-ip-address 0.0.0.0 --end-ip-address 0.0.0.0
```

That rule admits any Azure-hosted address, not only MCM's (anyone else would still need the
passwords). The stricter setup puts the Container Apps environment and the database in one
virtual network with private access only; it needs a virtual network made first and more
steps. Decide with MCM which one to use before real data goes in. The choice is fixed when the
server is made: moving to private access later means a new server and a restore into it.

For the bootstrap below, also allow Cloud Shell's address for a few minutes:

```sh
MYIP=$(curl -s https://api.ipify.org)
az postgres flexible-server firewall-rule create -g $RG -s $PG -n bootstrap \
  --start-ip-address $MYIP --end-ip-address $MYIP
```

### 2. Database roles and database

Make two more passwords (`openssl rand -base64 32`), for `mcm_owner` (migrations) and `mcm_app`
(the app), and store them. Then:

```sh
read -rs OWNER_PASSWORD
read -rs APP_PASSWORD
PGPASSWORD="$PG_ADMIN_PASSWORD" psql "host=$PG.postgres.database.azure.com dbname=postgres user=mcmadmin sslmode=require" \
  -v owner_password="$OWNER_PASSWORD" -v app_password="$APP_PASSWORD" -v environment=production \
  -f deploy/db/bootstrap-managed.sql
az postgres flexible-server firewall-rule delete -g $RG -s $PG -n bootstrap --yes
```

`environment` is `production` only for the real system; anything else (`pilot`, `test`) shows
the "synthetic data" banner. It can't be changed later.

### 3. Registry, image and pull identity

```sh
az acr create -g $RG -n $ACR --sku Basic
VERSION=$(git describe --tags --always)        # the version being deployed
az acr build -r $ACR -t mcm-casemanager:$VERSION .

# An identity the app pulls its image with, allowed to pull before the app exists.
az identity create -g $RG -n mcm-pull
PULL_IDENTITY_ID=$(az identity show -g $RG -n mcm-pull --query id -o tsv)
az role assignment create --role AcrPull \
  --assignee-object-id $(az identity show -g $RG -n mcm-pull --query principalId -o tsv) \
  --assignee-principal-type ServicePrincipal --scope $(az acr show -n $ACR --query id -o tsv)
```

### 4. Create the app

The app's logs (JSON lines on the console, record ids only, never client data: SEC-8) go to a
Log Analytics workspace that keeps them **30 days**, so a problem a user reports can be looked
into afterwards. Only people with access to MCM's subscription can read them.

```sh
az monitor log-analytics workspace create -g $RG -n $LOGS -l $LOC --retention-time 30
LOGS_ID=$(az monitor log-analytics workspace show -g $RG -n $LOGS --query customerId -o tsv)
LOGS_KEY=$(az monitor log-analytics workspace get-shared-keys -g $RG -n $LOGS --query primarySharedKey -o tsv)

az containerapp env create -g $RG -n $ENV -l $LOC \
  --logs-destination log-analytics --logs-workspace-id $LOGS_ID --logs-workspace-key "$LOGS_KEY"
unset LOGS_KEY
ENV_ID=$(az containerapp env show -g $RG -n $ENV --query id -o tsv)

HOST=$PG.postgres.database.azure.com
CONN_APP="Host=$HOST;Database=mcm;Username=mcm_app;Password=$APP_PASSWORD;SSL Mode=VerifyFull"
CONN_OWNER="Host=$HOST;Database=mcm;Username=mcm_owner;Password=$OWNER_PASSWORD;SSL Mode=VerifyFull"

# Sign-in providers and mail, one `read -rs` each (see the provider and mail runbooks).
read -rs MICROSOFT_CLIENT_ID;  read -rs MICROSOFT_CLIENT_SECRET;  read -rs MICROSOFT_MCM_TENANT_ID
read -rs GOOGLE_CLIENT_ID;     read -rs GOOGLE_CLIENT_SECRET
read -rs MAIL_OAUTH_TENANT_ID; read -rs MAIL_OAUTH_CLIENT_ID;     read -rs MAIL_OAUTH_CLIENT_SECRET
read -rs MAIL_FROM

export LOC ENV_ID ACR VERSION DOMAIN PULL_IDENTITY_ID CONN_APP CONN_OWNER \
  MICROSOFT_CLIENT_ID MICROSOFT_CLIENT_SECRET MICROSOFT_MCM_TENANT_ID GOOGLE_CLIENT_ID GOOGLE_CLIENT_SECRET \
  MAIL_OAUTH_TENANT_ID MAIL_OAUTH_CLIENT_ID MAIL_OAUTH_CLIENT_SECRET MAIL_FROM
```

If MCM doesn't use a provider (or Microsoft 365 mail), first delete its secrets and its `env`
entries from `deploy/azure/containerapp.yaml` (a reference to a secret that isn't there fails).
Apple sign-in needs four more settings, `Authentication__Apple__*`, added the same way.

Create the app from the definition, filled in on the fly (the filled-in copy is never saved):

```sh
az containerapp create -g $RG -n $APP --yaml <(envsubst < deploy/azure/containerapp.yaml)
```

### 5. Check it

```sh
FQDN=$(az containerapp show -g $RG -n $APP --query properties.configuration.ingress.fqdn -o tsv)
curl -s https://$FQDN/healthz          # Healthy
curl -s https://$FQDN/readyz           # Healthy
```

The app applies the database migrations when it starts. **Don't sign in on this address**:
passkeys and the sign-in providers belong to the domain, set up next.

### 6. Domain and certificate

```sh
az containerapp hostname add -g $RG -n $APP --hostname $DOMAIN
# Shows the TXT and CNAME records to create at the DNS provider; create them, then:
az containerapp hostname bind -g $RG -n $APP --hostname $DOMAIN \
  --environment $ENV --validation-method CNAME
curl -s https://$DOMAIN/healthz
```

Azure issues and renews the certificate itself (a managed certificate).

### 7. First Administrator

```sh
az containerapp exec -g $RG -n $APP --container app \
  --command "dotnet Mcm.CaseManager.dll first-administrator-code Your Name"
```

(The rest of the line is the name; no quotes needed. A "Cannot load library libgssapi_krb5"
line before the code is harmless.) Sign in at `https://$DOMAIN/` and enter
the code it printed: it works once, for one day, and only while there is no Administrator.
If malware scanning is on, check it as [malware scanning](malware-scanning.md) says (on a test
deployment, never production).

### 8. Backups for 90 days (REL-4)

The server keeps 35 days of point-in-time restore by itself, with at most a few minutes of
changes at risk (REL-1). For 90 days, add an Azure Backup vault with long-term retention:
weekly backups kept **90 days**, not longer: backups older than the retention period must be
gone (REL-4), so records destroyed under a retention policy don't live on in them.

```sh
az extension add --name dataprotection --upgrade
# Azure requires "always-on" soft delete: a backup that is deleted (not one that expires) is
# kept 14 more days, and the vault can't be deleted until those days have passed.
az dataprotection backup-vault create -g $RG --vault-name $VAULT -l $LOC --type SystemAssigned \
  --storage-settings datastore-type="VaultStore" type="GeoRedundant" \
  --soft-delete-state AlwaysOn --retention-duration-in-days 14
az dataprotection backup-policy get-default-policy-template \
  --datasource-type AzureDatabaseForPostgreSQLFlexibleServer > policy.json
sed -i 's/"P3M"/"P90D"/' policy.json      # the template keeps 3 months; REL-4 says 90 days
az dataprotection backup-policy create -g $RG --vault-name $VAULT -n weekly-90-days --policy policy.json
```

Then give the vault access to the server and protect it. (After a restore, these are the
commands to run again for the new server, with `PG` set to it.)

```sh
# The vault reads the server with its own identity.
VAULT_PRINCIPAL=$(az dataprotection backup-vault show -g $RG --vault-name $VAULT --query identity.principalId -o tsv)
PG_ID=$(az postgres flexible-server show -g $RG -n $PG --query id -o tsv)
az role assignment create --assignee-object-id $VAULT_PRINCIPAL --assignee-principal-type ServicePrincipal \
  --role "PostgreSQL Flexible Server Long Term Retention Backup Role" --scope $PG_ID
az role assignment create --assignee-object-id $VAULT_PRINCIPAL --assignee-principal-type ServicePrincipal \
  --role Reader --scope $(az group show -n $RG --query id -o tsv)
```

Wait a minute for the roles to apply, then protect the server and take a first backup:

```sh
POLICY_ID=$(az dataprotection backup-policy show -g $RG --vault-name $VAULT -n weekly-90-days --query id -o tsv)
az dataprotection backup-instance initialize --datasource-type AzureDatabaseForPostgreSQLFlexibleServer \
  -l $LOC --policy-id $POLICY_ID --datasource-id $PG_ID > instance.json
az dataprotection backup-instance validate-for-backup -g $RG --vault-name $VAULT --backup-instance instance.json
az dataprotection backup-instance create -g $RG --vault-name $VAULT --backup-instance instance.json
BI=$(az dataprotection backup-instance list -g $RG --vault-name $VAULT \
  --query "[?properties.dataSourceInfo.resourceID=='$PG_ID'].name" -o tsv)
# A few minutes later, when the status is ProtectionConfigured:
az dataprotection backup-instance show -g $RG --vault-name $VAULT -n $BI --query properties.protectionStatus.status -o tsv
az dataprotection backup-instance adhoc-backup -g $RG --vault-name $VAULT -n $BI --rule-name BackupWeekly
az dataprotection job list -g $RG --vault-name $VAULT -o table      # "Completed" after about 10 minutes
rm policy.json instance.json
```

## Upgrade

Migrations run when the app starts, so the old and the new version must never run side by
side. Stop the old revision first, then start the new one (users lose their open pages for a
few minutes: upgrade outside working hours). The app runs in **multiple-revision mode** for
this: in single-revision mode Azure starts a deactivated revision again while it brings up the
new one. An app made before December 2026 may still be in single mode; switch it once:

```sh
az containerapp revision set-mode -g $RG -n $APP --mode multiple
az containerapp ingress traffic set -g $RG -n $APP --revision-weight latest=100
```

**Exactly one revision may be active.** In multiple-revision mode, any change that makes a new
revision (`az containerapp update` with a new image, settings or `--yaml`) leaves the old one
running beside it. Before such a change, deactivate the running revision as below; after any
change, `az containerapp revision list -g $RG -n $APP -o table` must list one revision, and if
it lists two, deactivate the older one with `az containerapp revision deactivate --revision
<its name>`. Traffic is pinned to a revision by name (below), so after any change that makes
a new revision, also run the `NEW=...` and `traffic set` lines from the upgrade steps. The
commands below that pick "the active revision" stop if there are two.

Then, for every upgrade:

```sh
VERSION=<new version tag>                          # <Version> in Directory.Build.props, raised for every deploy
git fetch --tags && git checkout $VERSION          # build exactly that version
az acr build -r $ACR -t mcm-casemanager:$VERSION .
OLD=$(az containerapp revision list -g $RG -n $APP --query "[?properties.active].name" -o tsv)
[ $(echo "$OLD" | wc -w) -eq 1 ] && az containerapp revision deactivate -g $RG -n $APP --revision $OLD \
  && az containerapp revision list -g $RG -n $APP --query "[?properties.active].name" -o tsv
```

**Stop here** unless the last command printed nothing (no active revision). If nothing ran
because two revisions were active, deactivate the older one first (above). If Azure refused to
deactivate it, don't go on: the new version would start while the old one still runs. Ask for
help instead. Otherwise:

```sh
az containerapp update -g $RG -n $APP --container-name app --image $ACR.azurecr.io/mcm-casemanager:$VERSION
NEW=$(az containerapp show -g $RG -n $APP --query properties.latestRevisionName -o tsv)
echo $NEW                                                    # the revision the update just made
az containerapp ingress traffic set -g $RG -n $APP --revision-weight $NEW=100
az containerapp revision list -g $RG -n $APP --all -o table  # only the new one Active, with 100 traffic
curl -s https://$DOMAIN/readyz
```

Sending the traffic to the new revision **by name** matters: right after the update, Azure can
still count the revision you just stopped as the "latest ready" one, and a `latest=100` traffic
rule then sends every request to it, so every page answers "404 Not Found" although the new
revision is running and healthy (seen on the demo, December 2026). Check that `$NEW` is the
revision with the new image in the list before going on.

If the list shows the old revision active again, deactivate it at once and check the mode
(`az containerapp show -g $RG -n $APP --query properties.configuration.activeRevisionsMode`
must say `Multiple`).

## Check the backups

- Portal > the server > **Backup and restore**: the earliest restore point should be about 35
  days ago, and the newest a few minutes ago.
- The newest weekly backup in the vault is under a week old:

  ```sh
  PG_ID=$(az postgres flexible-server show -g $RG -n $PG --query id -o tsv)
  BI=$(az dataprotection backup-instance list -g $RG --vault-name $VAULT \
    --query "[?properties.dataSourceInfo.resourceID=='$PG_ID'].name" -o tsv)
  az dataprotection recovery-point list -g $RG --vault-name $VAULT --backup-instance-name $BI \
    --query "[].properties.recoveryPointTime" -o tsv
  ```

## Restore

### To a moment in the last 35 days

Point-in-time restore always makes a **new** server; the old one stays as it was.

The new server has no firewall rules of its own, so the second command adds the app's.

```sh
NEW=$PG-r1
az postgres flexible-server restore -g $RG -n $NEW --source-server $PG \
  --restore-time "2026-12-14T15:30:00-06:00" --geo-redundant-backup Enabled
az postgres flexible-server firewall-rule create -g $RG -s $NEW -n allow-azure \
  --start-ip-address 0.0.0.0 --end-ip-address 0.0.0.0     # or the private network setup
```

Point the app at it, one secret at a time read with `read -rs` as in step 4:

```sh
HOST=$NEW.postgres.database.azure.com
read -rs APP_PASSWORD; read -rs OWNER_PASSWORD
az containerapp secret set -g $RG -n $APP --secrets \
  conn-app="Host=$HOST;Database=mcm;Username=mcm_app;Password=$APP_PASSWORD;SSL Mode=VerifyFull" \
  conn-owner="Host=$HOST;Database=mcm;Username=mcm_owner;Password=$OWNER_PASSWORD;SSL Mode=VerifyFull"
ACTIVE=$(az containerapp revision list -g $RG -n $APP --query "[?properties.active].name" -o tsv)
[ $(echo "$ACTIVE" | wc -w) -eq 1 ] && az containerapp revision restart -g $RG -n $APP --revision $ACTIVE
```

(If the restart didn't run, two revisions are active: see "Exactly one revision" under Upgrade.)
Then:

1. Sign in as a Director or the Administrator and run **Audit check**: the audit chains must
   still check out.
2. From now on the server is `$NEW`: run `OLDPG=$PG; PG=$NEW`, and use it in every later
   command.
3. Add the new server to the backup vault: the vault doesn't follow the app. Run the second
   and third command blocks of step 8 (access and protection), not the vault and policy
   creation.
4. Stop the old server (`az postgres flexible-server stop -g $RG -n $OLDPG`). Azure starts a stopped server again
   after 7 days: once the new one has run for a week and its backups are checked, delete the
   old one (`az postgres flexible-server delete`). Remove it from the vault first: vault >
   **Backup instances** > the old server > **Stop backup**, keeping the backups until they
   expire.

### From a weekly backup (older than 35 days)

The vault restores a database dump (custom format) to a storage account. Build a new server
and load it:

1. Restore the recovery point: vault > **Backup instances** > the server > **Restore** >
   *Restore as files*, to a storage container. Download the dump file to Cloud Shell
   (`az storage blob download ...`).
2. Make a new server and its firewall rules as in steps 1 and 1's network access (with the
   `azure.extensions` parameter), as `NEW`.
3. Make the roles and an empty `mcm` database, **without** the rest of the bootstrap (the dump
   holds the schema, the environment table and the data). The passwords are the ones in MCM's
   password manager (a new session doesn't have them):

   ```sh
   read -rs PG_ADMIN_PASSWORD; read -rs OWNER_PASSWORD; read -rs APP_PASSWORD
   PGPASSWORD="$PG_ADMIN_PASSWORD" psql "host=$NEW.postgres.database.azure.com dbname=postgres user=mcmadmin sslmode=require" \
     -v owner_password="$OWNER_PASSWORD" -v app_password="$APP_PASSWORD" <<'SQL'
   \set ON_ERROR_STOP on
   CREATE ROLE mcm_audit NOLOGIN;
   CREATE ROLE mcm_owner LOGIN PASSWORD :'owner_password';
   CREATE ROLE mcm_app LOGIN PASSWORD :'app_password';
   GRANT mcm_audit TO mcm_owner;
   GRANT mcm_owner TO CURRENT_USER;
   CREATE DATABASE mcm OWNER mcm_owner;
   REVOKE ALL ON DATABASE mcm FROM PUBLIC;
   GRANT CONNECT, TEMPORARY ON DATABASE mcm TO mcm_app;
   ALTER DATABASE mcm SET timezone = 'UTC';
   \connect mcm
   REVOKE CREATE ON SCHEMA public FROM PUBLIC;
   GRANT CREATE ON SCHEMA public TO mcm_owner;
   SQL
   ```

   (Check these lines against `deploy/db/bootstrap-managed.sql`, which is the source: copy any
   role or grant it has that this list lacks, but not its environment table.)
4. Load the dump as `mcm_owner`, keeping each object's owner (the audit schema and its
   functions belong to `mcm_audit`, which `mcm_owner` is a member of):

   ```sh
   PGPASSWORD="$OWNER_PASSWORD" pg_restore --role=mcm_owner --exit-on-error \
     -d "host=$NEW.postgres.database.azure.com dbname=mcm user=mcm_owner sslmode=require" <dump file>
   PGPASSWORD="$OWNER_PASSWORD" psql "host=$NEW.postgres.database.azure.com dbname=mcm user=mcm_owner sslmode=require" \
     -c '\dn' -c "SELECT problem FROM audit.verify_chain('change')" -c "SELECT problem FROM audit.verify_chain('access')"
   ```

   `\dn` must show `audit` owned by `mcm_audit` and `mcm` by `mcm_owner`, and both chain
   checks an empty problem.

5. Point the app at it and finish as for a point-in-time restore above.

Practise this once on a test deployment before it is needed: it is the slow path (REL-2 allows
a day).

## Test a restore (every quarter)

REL-2 requires a tested restore every quarter and before go-live. The test touches nothing in
production: only the first command of [Restore](#to-a-moment-in-the-last-35-days) (making a
new server) applies, not the steps after it.

1. Restore to a new server: `NEW=$PG-test`, the `az postgres flexible-server restore` command.
   A restored server has no firewall rules: add `allow-azure` on it (for the test app in step 3)
   and Cloud Shell's address (`bootstrap`), both as in step 1 with `-s $NEW`.
2. Check the data and the audit chains (with the `mcm_owner` password from the password manager):

   ```sh
   read -rs OWNER_PASSWORD
   PGPASSWORD="$OWNER_PASSWORD" psql "host=$NEW.postgres.database.azure.com dbname=mcm user=mcm_owner sslmode=require" \
     -c "SELECT (SELECT count(*) FROM mcm.person) AS people, (SELECT count(*) FROM mcm.case_file) AS cases" \
     -c "SELECT problem FROM audit.verify_chain('change')" -c "SELECT problem FROM audit.verify_chain('access')"
   ```

   The counts should match what the app shows; both problems empty.
3. Check the app starts on it: a temporary app with **no public address and no mail or
   sign-in settings** (so it can't email anyone or be reached):

   ```sh
   read -rs APP_PASSWORD
   PULL_IDENTITY_ID=$(az identity show -g $RG -n mcm-pull --query id -o tsv)
   az containerapp create -g $RG -n mcm-test --environment $ENV \
     --image $ACR.azurecr.io/mcm-casemanager:<running version> \
     --registry-server $ACR.azurecr.io --registry-identity $PULL_IDENTITY_ID --user-assigned $PULL_IDENTITY_ID \
     --ingress internal --target-port 8080 --min-replicas 1 --max-replicas 1 \
     --secrets conn-app="Host=$NEW.postgres.database.azure.com;Database=mcm;Username=mcm_app;Password=$APP_PASSWORD;SSL Mode=VerifyFull" \
               conn-owner="Host=$NEW.postgres.database.azure.com;Database=mcm;Username=mcm_owner;Password=$OWNER_PASSWORD;SSL Mode=VerifyFull" \
     --env-vars ASPNETCORE_ENVIRONMENT=Production ConnectionStrings__App=secretref:conn-app ConnectionStrings__Migrations=secretref:conn-owner
   az containerapp logs show -g $RG -n mcm-test --container mcm-test --tail 30   # "Application started"
   ```

4. Delete both: `az containerapp delete -g $RG -n mcm-test --yes` and
   `az postgres flexible-server delete -g $RG -n $NEW --yes`. They hold real data.
5. Note the date, how long the restore took, and the result in MCM's restore-test log.

## Rotate secrets

Read every new value with `read -rs`, as in step 4.

- **Database passwords:** connect with `psql` as `mcmadmin` and run `\password mcm_app` (it
  asks for the new one without showing or saving it), then set the matching `conn-app`
  secret (as in "Restore") and restart the app. Then the same for `mcm_owner` and `conn-owner`.
- **Database admin password:** `read -rs PG_ADMIN_PASSWORD` then
  `az postgres flexible-server update -g $RG -n $PG --admin-password "$PG_ADMIN_PASSWORD"`.
- **Sign-in provider and mail secrets:** make the new one at the provider,
  `read -rs VALUE; az containerapp secret set -g $RG -n $APP --secrets google-client-secret="$VALUE"`
  (the secret's name from `deploy/azure/containerapp.yaml`), restart, then delete the old one
  at the provider.

Every new secret goes into MCM's password manager first.

## Certificates

Nothing to do: Azure renews the managed certificate for the domain, and the database server's
certificate. If the domain's DNS records change, Azure can't renew: keep the CNAME.

## Move to another host

Take the full export (ADM-3) or a database dump (`pg_dump -Fc` as `mcm_owner`), and follow the
target's runbook ([Compose](compose.md), [Kubernetes](kubernetes.md)) with a restore from it.
Data-protection keys are in the database, so nothing else moves. Delete the Azure resource
group only after the new host has run for a while and its backups are checked.
