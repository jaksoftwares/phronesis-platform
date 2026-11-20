#!/bin/sh
# Runs once, when the PostgreSQL volume is first created: one database and one login role per environment.
# Each role owns only its own database; neither is a superuser.
set -eu

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
  -v prod_password="$PROD_DB_PASSWORD" -v staging_password="$STAGING_DB_PASSWORD" <<'SQL'
CREATE ROLE phronesis_prod LOGIN PASSWORD :'prod_password';
CREATE DATABASE phronesis_prod OWNER phronesis_prod;
REVOKE ALL ON DATABASE phronesis_prod FROM PUBLIC;

CREATE ROLE phronesis_staging LOGIN PASSWORD :'staging_password';
CREATE DATABASE phronesis_staging OWNER phronesis_staging;
REVOKE ALL ON DATABASE phronesis_staging FROM PUBLIC;
SQL
