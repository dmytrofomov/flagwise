#!/bin/sh
# Writes pgbouncer.ini and the user list, then runs PgBouncer in the foreground.
#   PGBOUNCER_USERS        space-separated login roles; each needs <ROLE>_DB_PASSWORD
#   PGBOUNCER_UPSTREAM     PostgreSQL host (default postgres), PGBOUNCER_UPSTREAM_PORT (default 5432)
#   PGBOUNCER_POOL_SIZE    server connections per database and role (default 10)
#   PGBOUNCER_MAX_CLIENTS  client connections across all pools (default 2000)
set -eu
: "${PGBOUNCER_USERS:?PGBOUNCER_USERS is not set}"
dir=/run/pgbouncer
umask 077

: > "$dir/userlist.txt"
for user in $PGBOUNCER_USERS; do
  case "$user" in *[!a-z0-9_]*|'') echo "pgbouncer: invalid role name '$user'" >&2; exit 1 ;; esac
  variable="$(echo "${user}_DB_PASSWORD" | tr '[:lower:]' '[:upper:]')"
  eval "password=\${$variable:-}"
  [ -n "$password" ] || { echo "pgbouncer: $variable is not set" >&2; exit 1; }
  # Plain passwords let PgBouncer answer SCRAM from clients and perform SCRAM towards PostgreSQL.
  printf '"%s" "%s"\n' "$user" "$(printf '%s' "$password" | sed 's/"/""/g')" >> "$dir/userlist.txt"
done

cat > "$dir/pgbouncer.ini" <<INI
[databases]
* = host=${PGBOUNCER_UPSTREAM:-postgres} port=${PGBOUNCER_UPSTREAM_PORT:-5432}

[pgbouncer]
listen_addr = 0.0.0.0
listen_port = 6432
unix_socket_dir =
auth_type = scram-sha-256
auth_file = $dir/userlist.txt
; Transaction pooling: session state (SET, LISTEN, session advisory locks) is not allowed through
; this port. Wolverine storage and migrations connect to PostgreSQL directly.
pool_mode = transaction
default_pool_size = ${PGBOUNCER_POOL_SIZE:-10}
max_client_conn = ${PGBOUNCER_MAX_CLIENTS:-2000}
max_prepared_statements = 200
ignore_startup_parameters = extra_float_digits
log_connections = 0
log_disconnections = 0
INI

exec pgbouncer "$dir/pgbouncer.ini"
