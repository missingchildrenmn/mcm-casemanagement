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

# Plain "docker compose" in this folder. (The restore test points it at its own project with
# COMPOSE_PROJECT_NAME / COMPOSE_FILE / COMPOSE_ENV_FILES.)
compose="docker compose"

target=""
while [ $# -gt 0 ]; do
    case "$1" in
        --time)
            if [ $# -lt 2 ] || [ -z "$2" ]; then
                echo "--time needs a moment, for example --time \"2026-12-14 15:30:00-06\"" >&2
                exit 2
            fi
            target="$2"; shift 2 ;;
        -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done

restore_args=(--delta)
if [ -n "$target" ]; then
    restore_args+=(--type=time "--target=$target" --target-action=promote)
fi

# If the database still runs, send its newest changes to the backup storage first, so a
# restore to the newest moment loses nothing that was committed. Best effort: a broken or
# missing database simply skips this.
if [ -n "$($compose ps -q --status running db)" ]; then
    echo "Archiving the newest changes before stopping the database..."
    $compose stop proxy app
    $compose exec -T db psql -U postgres -d mcm -c "CHECKPOINT; SELECT pg_switch_wal();" >/dev/null 2>&1 \
        && $compose exec -T --user postgres db pgbackrest check \
        || echo "  (could not archive the newest changes; continuing)"
fi

echo "Stopping the proxy, app, backup service and database..."
$compose stop proxy app backup db

echo "Restoring the database files from the backup storage..."
$compose run --rm --no-deps --user postgres --entrypoint pgbackrest db \
    restore "${restore_args[@]}"

echo "Starting the database; it replays the archived WAL up to the chosen moment..."
$compose up -d db
# Wait until recovery has finished and the database accepts writes (the app runs migrations
# as soon as it starts), and until Docker reports it healthy (the other services wait for that).
# REL-2 allows one business day; give up after 24 hours.
ready=""
for i in $(seq 1 2880); do
    if [ "$($compose exec -T db psql -U postgres -d mcm -Atc 'SELECT pg_is_in_recovery()' 2>/dev/null)" = "f" ] \
        && [ "$(docker inspect -f '{{.State.Health.Status}}' "$($compose ps -q db)")" = "healthy" ]; then
        ready=yes
        break
    fi
    [ $((i % 12)) -eq 0 ] && echo "  still replaying ($((i / 12)) min)..."
    sleep 5
done
if [ -z "$ready" ]; then
    echo "The database did not finish recovery; see: $compose logs db" >&2
    exit 1
fi

echo "Starting the app, proxy and backup service..."
$compose up -d
echo "Done. Check the app, then follow the runbook's after-restore steps."
