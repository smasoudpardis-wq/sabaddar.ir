#!/usr/bin/env bash
# Idempotent database preparation, run by the db-init container as the Postgres superuser.
#  1. D05 bootstrap (roles, extensions, schemas) once per database;  2. login roles (members of the D05 group roles);  3. the Keycloak database.
set -euo pipefail
export PGOPTIONS="-c client_min_messages=warning"
if ! psql -d retailcloud -Atc "SELECT 1 FROM pg_roles WHERE rolname = 'rc_app'" | grep -q 1; then
  psql -v ON_ERROR_STOP=1 -q -d retailcloud -f /sql/00_bootstrap_superuser.sql
fi
psql -v ON_ERROR_STOP=1 -q -d retailcloud <<SQL
DO \$\$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rc_migrate') THEN
    CREATE ROLE rc_migrate LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB IN ROLE rc_migrator, rc_tenant_directory;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rc_app_login') THEN
    CREATE ROLE rc_app_login LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB IN ROLE rc_app;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rc_worker_login') THEN
    CREATE ROLE rc_worker_login LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB IN ROLE rc_worker;
  END IF;
END \$\$;
ALTER ROLE rc_migrate PASSWORD '${RC_MIGRATOR_PASSWORD}';
ALTER ROLE rc_app_login PASSWORD '${RC_APP_PASSWORD}';
ALTER ROLE rc_worker_login PASSWORD '${RC_WORKER_PASSWORD}';
SQL
psql -v ON_ERROR_STOP=1 -q -d postgres <<SQL
DO \$\$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'keycloak') THEN CREATE ROLE keycloak LOGIN; END IF;
END \$\$;
ALTER ROLE keycloak PASSWORD '${KC_DB_PASSWORD}';
SQL
psql -d postgres -Atc "SELECT 1 FROM pg_database WHERE datname = 'keycloak'" | grep -q 1 || psql -v ON_ERROR_STOP=1 -q -d postgres -c "CREATE DATABASE keycloak OWNER keycloak"
echo "database ready"
