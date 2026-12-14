#!/bin/bash
# MCM Case Manager: restore the database from the offsite backups (Docker Compose deployment).
#
#   ./restore.sh                                  # to the newest archived moment
#   ./restore.sh --time "2026-12-14 15:30:00-06"  # to a moment (point-in-time recovery)
#
# Run from this folder on the host, with the same .env as the deployment (the backup storage
# settings and MCM_BACKUP_CIPHER_PASS must match the ones the backups were made with).
# It stops the app, replaces the database files with the restored ones, starts everything
# again and waits until the database is up. Works on a new host with an empty volume too.
# Runbook: deploy/runbooks/compose.md "Restore".

set -euo pipefail
cd "$(dirname "$0")"

# The test script points this at its own project; normally plain "docker compose".
compose=${MCM_COMPOSE:-docker compose}

target=""
while [ $# -gt 0 ]; do
    case "$1" in
        --time) target="$2"; shift 2 ;;
        -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done

restore_args=(--delta)
if [ -n "$target" ]; then
    restore_args+=(--type=time "--target=$target" --target-action=promote)
fi

echo "Stopping the proxy, app, backup service and database..."
$compose stop proxy app backup db

echo "Restoring the database files from the backup storage..."
$compose run --rm --no-deps --user postgres --entrypoint pgbackrest db \
    restore "${restore_args[@]}"

echo "Starting the database (it replays the archived WAL before it accepts connections)..."
$compose up -d db
for _ in $(seq 1 360); do
    if $compose exec -T db pg_isready -q -U postgres -d mcm; then break; fi
    sleep 5
done
$compose exec -T db pg_isready -U postgres -d mcm

echo "Starting the app, proxy and backup service..."
$compose up -d
echo "Done. Check the app, then follow the runbook's after-restore steps."
