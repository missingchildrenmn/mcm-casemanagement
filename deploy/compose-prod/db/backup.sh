#!/bin/bash
# MCM Case Manager: scheduled base backups for the Docker Compose deployment.
#
# Runs in the "backup" service as the postgres user, next to the database. WAL is archived
# continuously by the database itself (archive_command); this loop adds the base backups that
# a restore starts from, and checks once an hour that archiving still works.
#
#   - a full backup when the newest full backup is older than MCM_BACKUP_FULL_DAYS (default 7)
#   - otherwise a differential backup when the newest backup is older than
#     MCM_BACKUP_DIFF_HOURS (default 24)
#
# pgBackRest expires old backups and WAL after each backup, by the retention settings in
# PGBACKREST_REPO1_RETENTION_FULL(_TYPE). The service is healthy only while the last pass
# succeeded (see the healthcheck in docker-compose.yml). Output holds no client data.

set -uo pipefail

full_days="${MCM_BACKUP_FULL_DAYS:-7}"
diff_hours="${MCM_BACKUP_DIFF_HOURS:-24}"
pause="${MCM_BACKUP_CHECK_SECONDS:-3600}"
ok_file=/tmp/pgbackrest/mcm-backup-ok

log() { echo "$(date -u +%Y-%m-%dT%H:%M:%SZ) mcm-backup: $*"; }

until pg_isready -q -h /var/run/postgresql; do
    log "waiting for the database"
    sleep 5
done

# Create the stanza (the backup repository's record of this database). Safe to rerun: it does
# nothing when the stanza already matches this database, and fails when the repository belongs
# to a different database, which is what we want.
until pgbackrest stanza-create; do
    log "stanza-create failed; retrying in 60 seconds"
    rm -f "$ok_file"
    sleep 60
done

newest() {
    # Newest stop time (epoch seconds) of the backups of type $1 ("full" or "any"), 0 if none.
    # Fails (and prints nothing) when the repository can't be read.
    local info value
    info=$(pgbackrest info --output=json) || return 1
    value=$(jq -e --arg t "$1" \
        '[.[0].backup[]? | select($t == "any" or .type == $t) | .timestamp.stop] | max // 0' \
        <<< "$info") || return 1
    [[ "$value" =~ ^[0-9]+$ ]] || return 1
    echo "$value"
}

while true; do
    status=0
    now=$(date +%s)
    last_full=$(newest full) || status=1
    last_any=$(newest any) || status=1

    if [ "$status" -eq 0 ]; then
        if [ $((now - last_full)) -ge $((full_days * 86400)) ]; then
            log "starting a full backup"
            pgbackrest backup --type=full || status=1
        elif [ $((now - last_any)) -ge $((diff_hours * 3600)) ]; then
            log "starting a differential backup"
            pgbackrest backup --type=diff || status=1
        fi
    fi

    # Proves the archive is reachable and the newest WAL arrives there.
    pgbackrest check || status=1

    if [ "$status" -eq 0 ]; then
        touch "$ok_file"
        log "ok"
    else
        rm -f "$ok_file"
        log "FAILED; see the messages above"
    fi
    sleep "$pause"
done
