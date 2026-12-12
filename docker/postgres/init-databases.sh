#!/bin/bash
# Runs once, when the PostgreSQL data directory is first created (docker-entrypoint-initdb.d).
# One database and one login role per service, each role owning only its own database:
# a service cannot open another service's data (AGENTS.md rule 1).
# Passwords come from <SERVICE>_DB_PASSWORD. No "set -u": the entrypoint may source this file.
set -eo pipefail

for service in accounts posts reports moderation; do
  variable="$(echo "${service}_DB_PASSWORD" | tr '[:lower:]' '[:upper:]')"
  password="${!variable}"
  if [ -z "$password" ]; then
    echo "init-databases.sh: $variable is not set" >&2
    exit 1
  fi

  psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
    -v service="$service" -v password="$password" <<'SQL'
CREATE ROLE :"service" LOGIN PASSWORD :'password';
CREATE DATABASE :"service" OWNER :"service";
REVOKE ALL ON DATABASE :"service" FROM PUBLIC;
SQL
done
