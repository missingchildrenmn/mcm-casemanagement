# PostgreSQL 18 with pgBackRest, for the single-host Docker Compose deployment.
# Build context: the deploy/ folder (see ../docker-compose.yml).
#
# The same image runs the database (which archives WAL with pgBackRest) and the backup service
# (which takes the scheduled full and differential backups). pgBackRest reads all of its
# settings from PGBACKREST_* environment variables (see ../env.example).

FROM postgres:18

# pgBackRest and jq come from the PostgreSQL apt repository the base image already trusts.
RUN apt-get update \
    && apt-get install -y --no-install-recommends pgbackrest jq \
    && rm -rf /var/lib/apt/lists/* \
    && rm -f /etc/pgbackrest.conf /etc/pgbackrest/pgbackrest.conf \
    && install -d -o postgres -g postgres -m 0750 /var/spool/pgbackrest /var/log/pgbackrest /tmp/pgbackrest \
    && install -d -m 0755 /bootstrap

COPY --chmod=0755 compose-prod/db/backup.sh /usr/local/bin/mcm-backup
COPY --chmod=0755 compose-prod/db/initdb/ /docker-entrypoint-initdb.d/
COPY --chmod=0644 db/bootstrap.sql /bootstrap/bootstrap.sql
