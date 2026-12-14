#!/bin/bash
# MCM Case Manager: end-to-end backup and restore test for the Docker Compose deployment
# (REL-2: "a restore is tested"). Runs on a developer machine with Docker; synthetic data only.
#
#   deploy/test/compose-restore-test.sh
#
# 1. Starts the production compose file with a local S3 store (compose-prod.test.yml, test.env).
# 2. Fills the database with synthetic data and waits for the first full backup.
# 3. Writes a marker row after that backup, so the restore must replay archived WAL to find it.
# 4. Deletes the database volume (a lost host) and runs compose-prod/restore.sh.
# 5. Checks that the row counts, the marker and both audit hash chains survived, and that the
#    app answers through the proxy.
# Leaves everything running for a look around; `docker compose -p mcm-restoretest down -v`
# removes it.

set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash on Windows: don't rewrite /paths in docker arguments

# pwd -W gives Git Bash's Windows form (S:/src/...), which docker understands; elsewhere pwd.
here="$(cd "$(dirname "$0")" && { pwd -W 2>/dev/null || pwd; })"
root="$(cd "$here/../.." && { pwd -W 2>/dev/null || pwd; })"
project=mcm-restoretest
# Through environment variables, not -f/-p arguments, so paths with spaces survive (restore.sh
# runs plain "docker compose" and picks these up too).
export COMPOSE_PROJECT_NAME="$project"
export COMPOSE_PATH_SEPARATOR=";"
export COMPOSE_FILE="$root/deploy/compose-prod/docker-compose.yml;$here/compose-prod.test.yml"
export COMPOSE_ENV_FILES="$here/test.env"
compose() { docker compose "$@"; }
psql_db() { compose exec -T db psql -U postgres -d mcm -v ON_ERROR_STOP=1 -At "$@"; }

step() { echo; echo "=== $*"; }
fail() { echo "FAILED: $*" >&2; exit 1; }

snapshot() {
    # Row counts of the main tables plus the audit chain heads; no client data.
    psql_db -c "
      SELECT string_agg(t || '=' || n, ' ' ORDER BY t) FROM (
        SELECT 'person' t, count(*) n FROM mcm.person UNION ALL
        SELECT 'inquiry', count(*) FROM mcm.inquiry UNION ALL
        SELECT 'task', count(*) FROM mcm.task UNION ALL
        SELECT 'document', count(*) FROM mcm.document UNION ALL
        SELECT 'change_log', count(*) FROM audit.change_log UNION ALL
        SELECT 'access_log', count(*) FROM audit.access_log
      ) s;"
}

step "Clean start"
compose down -v --remove-orphans >/dev/null 2>&1 || true

step "Starting the local S3 store and creating the bucket"
compose up -d s3
for _ in $(seq 1 30); do
    if docker run --rm --network "${project}_data" \
        -e AWS_ACCESS_KEY_ID=test-access-key -e AWS_SECRET_ACCESS_KEY=test-secret-key-not-real \
        -e AWS_DEFAULT_REGION=us-east-1 amazon/aws-cli --endpoint-url http://s3:9000 \
        s3 mb s3://mcm-backups >/dev/null 2>&1; then break; fi
    sleep 2
done
docker run --rm --network "${project}_data" \
    -e AWS_ACCESS_KEY_ID=test-access-key -e AWS_SECRET_ACCESS_KEY=test-secret-key-not-real \
    -e AWS_DEFAULT_REGION=us-east-1 amazon/aws-cli --endpoint-url http://s3:9000 \
    s3 ls s3://mcm-backups >/dev/null || fail "could not create the bucket in the local S3 store"

step "Building and starting the deployment"
compose up -d --build
for _ in $(seq 1 60); do
    if curl -ksf https://localhost:8443/readyz >/dev/null; then break; fi
    sleep 5
done
curl -ksf https://localhost:8443/readyz >/dev/null || fail "the app did not become ready through the proxy"

step "Filling the database with synthetic data"
dotnet run --project "$root/src/Mcm.CaseManager.SyntheticData" -- \
    "Host=localhost;Port=5434;Database=mcm;Username=mcm_app;Password=test-app"

step "Waiting for the first full backup"
for _ in $(seq 1 120); do
    if compose exec -T backup test -f /tmp/pgbackrest/mcm-backup-ok; then break; fi
    sleep 5
done
compose exec -T backup test -f /tmp/pgbackrest/mcm-backup-ok || fail "no successful backup pass"
compose exec -T backup pgbackrest info

step "Writing a marker after the backup, and waiting until its WAL is archived"
psql_db -c "CREATE TABLE public.restore_test_marker (written_at timestamptz NOT NULL);
            INSERT INTO public.restore_test_marker VALUES (now());" >/dev/null
compose exec -T backup pgbackrest check
before="$(snapshot)"
heads_before="$(psql_db -c "SELECT string_agg(chain || ':' || last_id, ',' ORDER BY chain) FROM audit.chain_head")"
echo "before: $before $heads_before"

step "Losing the database: removing its volume"
compose stop proxy app backup db
compose rm -f db backup >/dev/null
docker volume rm "${project}_db-data"

step "Restoring"
"$root/deploy/compose-prod/restore.sh"

step "Checking the restored database"
after="$(snapshot)"
heads_after="$(psql_db -c "SELECT string_agg(chain || ':' || last_id, ',' ORDER BY chain) FROM audit.chain_head")"
echo "after:  $after $heads_after"
[ "$before" = "$after" ] || fail "row counts differ"
[ "$heads_before" = "$heads_after" ] || fail "audit chain heads differ"
[ "$(psql_db -c "SELECT count(*) FROM public.restore_test_marker")" = "1" ] \
    || fail "the marker written after the backup is missing (WAL was not replayed)"
for chain in change access; do
    problem="$(psql_db -c "SELECT coalesce(problem, '') FROM audit.verify_chain('$chain')")"
    [ -z "$problem" ] || fail "audit $chain chain: $problem"
    echo "audit $chain chain verified"
done

for _ in $(seq 1 60); do
    if curl -ksf https://localhost:8443/readyz >/dev/null; then break; fi
    sleep 5
done
curl -ksf https://localhost:8443/readyz >/dev/null || fail "the app did not come back through the proxy"

step "PASSED: backup, loss and restore with WAL replay"
