# Runbook: Docker Compose on one host

For a volunteer who has never seen the system. Everything here runs on the host, in the
`deploy/compose-prod` folder of a checkout of this repository, as an account that may run
Docker. Requirements covered: REL-1, REL-2, REL-4, SEC-4, MNT-3, MNT-4.

What runs (`deploy/compose-prod/docker-compose.yml`):

| Service | What it does |
|---|---|
| `proxy` | Caddy. The only thing reachable from the network (ports 80 and 443). Gets and renews the TLS certificate by itself. |
| `app` | The MCM Case Manager. Stateless: everything it keeps is in the database. Applies database migrations when it starts. |
| `db` | PostgreSQL 18. Sends every change (WAL) to the offsite backup storage, at least every 5 minutes while anything changes. |
| `backup` | Takes a full backup every 7 days and a differential one every day, deletes backups older than the retention period, and checks once an hour that archiving works. |

Backups are encrypted on the host (AES-256) with `MCM_BACKUP_CIPHER_PASS` before they leave it,
and kept for 90 days (`MCM_BACKUP_RETENTION_DAYS`). At most about 5 minutes of changes can be
lost if the host is lost (REL-1 allows 15).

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
- [When something is wrong](#when-something-is-wrong)

## Before you start

You need:

1. **A Linux host** (a small cloud VM is enough: 2 CPUs, 4 GB memory, 40 GB disk) with Docker
   Engine and the Compose plugin (2.20 or later), a firewall that allows only ports 22 (SSH, preferably from
   known addresses only), 80 and 443, and automatic security updates. Use a VM whose disk is
   encrypted at rest (SEC-4): most cloud providers do this by default; on your own hardware,
   use LUKS full-disk encryption.
2. **A domain name** (for example `cases.example.org`) whose DNS A (and AAAA) record points at
   the host.
3. **S3-compatible object storage in a different location** (another provider or region than
   the host), with a bucket for the backups and an access key that can only read and write
   that bucket. Turn on the provider's own encryption at rest too. Do not turn on object lock
   or versioning that keeps deleted files: retention must really delete old backups (REL-4,
   RET-6).
4. **MCM's password manager**, to keep the values from `.env` (see [Secrets](#rotate-secrets)).

## Deploy

1. Get the code and the settings file:

   ```sh
   git clone https://github.com/missingchildrenmn/mcm-casemanagement.git
   cd mcm-casemanagement/deploy/compose-prod
   cp env.example .env
   chmod 600 .env
   ```

2. Fill in every value in `.env`. Make each password and the backup passphrase with
   `openssl rand -base64 32`. Set `MCM_ENVIRONMENT=production` only for the real system
   (anything else shows the "synthetic data" banner).
3. **Store `.env` in MCM's password manager now.** Without `MCM_BACKUP_CIPHER_PASS` no backup
   can ever be restored.
4. Start everything:

   ```sh
   docker compose up -d --build
   docker compose ps          # all five services "running"; db "healthy"
   docker compose logs -f app # stop with Ctrl+C once you see "Application started"
   ```

5. Turn on at least one sign-in provider ([sign-in providers](sign-in-providers.md)): fill in
   its `MCM_*` values in `.env` and run `docker compose up -d app`.
6. Make yourself the first Administrator. Nobody can approve requests until there is one, so
   this is the only step done from the command line:

   ```sh
   docker compose exec app dotnet Mcm.CaseManager.dll first-administrator-code "Your Name"
   ```

   It prints a code that works once, for one day. Open `https://<your domain>/`, sign in with
   your Microsoft, Google or Apple account, and enter your name and the code: you are the
   Administrator at once. From then on, every other person gets a code from you in the app
   (Access codes) and you approve their request (Access requests). The command refuses to run
   once an Administrator exists.
7. Within a few minutes the backup service takes the first full backup. Then
   [check the backups](#check-the-backups); `backup` turns "healthy" after its first
   successful pass.

If the first start fails part-way (a wrong value in `.env`), the database may be left
half-created. On a new deployment with no data yet, start over with
`docker compose down -v` (this deletes the database volume) and `docker compose up -d --build`.

## Upgrade

Migrations run automatically when the new app version starts, and are safe to rerun.

```sh
cd mcm-casemanagement
git fetch --tags
git checkout <new version tag>
cd deploy/compose-prod
docker compose exec backup pgbackrest backup --type=diff   # a fresh restore point first
docker compose up -d --build
docker compose logs -f app
```

The backup command must end with "backup command end: completed successfully". If it fails
with "unable to acquire lock", the hourly pass is running: wait a few minutes and run it again.
Don't upgrade without that fresh backup.

If `.env` names a published image (`MCM_APP_IMAGE`), change its tag there instead of checking out
code, and run `docker compose pull app && docker compose up -d` (no `--build`).

If the new version does not start, check `docker compose logs app`. To go back, check out the
previous tag and run `docker compose up -d --build` again; if a migration already ran and the
old version refuses the newer database, [restore](#restore) to the moment before the upgrade.

PostgreSQL minor updates come with `docker compose build --pull db && docker compose up -d db`.
A major PostgreSQL upgrade (18 to 19) is a separate, planned job: back up, then
[move](#move-to-another-host) into a new deployment built on the new version.

## Check the backups

```sh
docker compose ps backup                   # "healthy" = the last hourly pass succeeded
docker compose logs --tail 50 backup       # each pass ends with "ok" or "FAILED"
docker compose exec backup pgbackrest info # backups kept, oldest and newest restore points
```

`pgbackrest info` lists each full (`F`), differential (`D`) backup and the WAL range; "wal
archive min/max" must move forward over time. Check this at least once a month, and after
every upgrade. If `backup` is "unhealthy", read its log: the usual causes are a wrong or
expired storage key, a full bucket, or the storage being unreachable.

## Restore

Use this when the database is lost or damaged, or to go back to a moment before a mistake.
Everything changed after the chosen moment is lost, so be sure of the time.

1. Tell the users the system is down. Note the time of the problem, in your local time with
   its UTC offset (for example `2026-12-14 15:30:00-06`).
2. On the host (or a new host set up as in [Deploy](#deploy) steps 1-3, with the **same
   `.env`**):

   ```sh
   cd mcm-casemanagement/deploy/compose-prod
   ./restore.sh                                     # newest possible moment
   ./restore.sh --time "2026-12-14 15:25:00-06"     # or: a moment before the problem
   ```

   The script stops the app, replaces the database files with the restored ones, replays the
   archived changes up to the chosen moment, and starts everything again. Large databases
   take longer; REL-2 allows one business day.
3. After the restore:
   - Sign in and check the latest records you expect to see.
   - Check the audit trail is intact. Both lines must show an empty `problem`:

     ```sh
     docker compose exec db psql -U postgres -d mcm -c "SELECT * FROM audit.verify_chain('change')" -c "SELECT * FROM audit.verify_chain('access')"
     ```

   - Take a fresh full backup: `docker compose exec backup pgbackrest backup --type=full`.
   - Write down what happened, when, and the moment restored to, in MCM's incident log.

## Test a restore (every quarter)

REL-2 requires a tested restore every quarter and before go-live. Never test on the
production host. On a separate machine with Docker:

1. Set up the deployment as in [Deploy](#deploy) steps 1-2, with the production `.env` values
   for `MCM_BACKUP_*` (if the provider offers read-only keys, use one), `MCM_DOMAIN=localhost`
   (Caddy then uses its own local certificate), and **`MCM_DB_ARCHIVE_MODE=off`**, so the test
   database never writes into the production backups. Don't start the `backup` service either:

   ```sh
   docker compose run --rm --no-deps --user postgres --entrypoint pgbackrest db restore
   docker compose up -d db app proxy
   ```

   Open `https://localhost/` on the test machine (accept the certificate warning) once
   `docker compose logs app` shows "Application started".

2. Check record counts against production's dashboard, and run the audit chain check from
   [Restore](#restore) step 3.
3. Time it from start to "app answers"; record the date, duration and result in MCM's
   restore-test log.
4. Delete the test machine and its volumes (`docker compose down -v`): it holds real data.

The repository's own automated test, `deploy/test/compose-restore-test.sh`, does the same with
synthetic data and a local S3 store; developers run it after changing anything in
`deploy/compose-prod`.

## Rotate secrets

Rotate when a volunteer with access leaves, after a suspected breach, and otherwise yearly.
Update MCM's password manager each time.

| Secret | How |
|---|---|
| `MCM_APP_PASSWORD` / `MCM_OWNER_PASSWORD` | `docker compose exec db psql -U postgres -c "ALTER ROLE mcm_app PASSWORD '<new>'"` (or `mcm_owner`), change `.env`, then `docker compose up -d app`. |
| `MCM_PG_SUPERUSER_PASSWORD` | `docker compose exec db psql -U postgres -c "ALTER ROLE postgres PASSWORD '<new>'"`, then change `.env`. |
| Storage key (`MCM_BACKUP_S3_KEY*`) | Create a new key at the provider, change `.env`, `docker compose up -d db backup`, check the backups, then delete the old key. |
| `MCM_BACKUP_CIPHER_PASS` | Cannot be changed for existing backups. To change it: point `MCM_BACKUP_PATH` at a new folder, set the new passphrase, `docker compose up -d db backup` (a new full backup starts), and keep the old passphrase until the old folder ages past the retention period; then delete the old folder. |

## Certificates

Caddy gets the certificate from Let's Encrypt (or ZeroSSL) and renews it about 30 days before
it expires, by itself. Nothing to do unless the certificate authority emails
`MCM_ACME_EMAIL` about a problem. Then check `docker compose logs proxy`: the usual causes are
DNS not pointing at the host, or ports 80/443 blocked. Certificates are stored in the
`caddy-data` volume; deleting it only makes Caddy request a new one.

## Move to another host

1. Set up the new host as in [Deploy](#deploy) steps 1-3, with the same `.env`. Don't start it.
2. On the old host: `docker compose stop proxy app`, then
   `docker compose exec backup pgbackrest backup --type=diff` and `docker compose stop`.
3. On the new host: `./restore.sh` (it restores into the empty volume and starts everything).
4. Point the DNS record at the new host; Caddy gets a certificate once DNS has moved.
5. Check as in [Restore](#restore) step 3. When all is well, on the old host run
   `docker compose down -v` and wipe or delete the machine: it still holds the data.

## When something is wrong

| Symptom | Look at |
|---|---|
| Site doesn't load | `docker compose ps`; `docker compose logs proxy app` |
| "502" from the proxy | the app isn't ready: `docker compose logs app` (database reachable? migration error?) |
| `backup` unhealthy | `docker compose logs backup`; storage key, bucket, network |
| Disk filling up | `df -h`; if WAL piles up in the database volume, archiving is failing: fix the backup storage first |

Logs hold record IDs only, never names or case details, so they can be shared with a helper.
