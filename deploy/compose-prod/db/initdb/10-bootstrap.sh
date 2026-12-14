#!/bin/sh
# Runs once, when the database volume is first created (never after a restore: a restored
# data folder already holds the roles and the database).
set -e
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
    -v owner_password="$MCM_OWNER_PASSWORD" \
    -v app_password="$MCM_APP_PASSWORD" \
    -v environment="$MCM_ENVIRONMENT" \
    -f /bootstrap/bootstrap.sql
