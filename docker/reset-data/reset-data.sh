#!/bin/sh
# Empties every service database and broker queue while the services keep running (ADR 0010).
# Keeps the schema, EF migration history and Wolverine's node, assignment and control tables,
# so no service restarts or loses leadership. In-flight messages are lost.
#
#   COMPOSE   compose command for the containers (default "docker compose")
#   RABBITMQ  compose command for the rabbitmq container (default COMPOSE; empty skips the queues)
#   POSTGRES  compose command for the postgres container (default COMPOSE; empty skips the databases)
#   DATABASES service databases to empty (default "accounts posts reports moderation")
#
# On staging the broker and the databases live on different VMs: run it on the broker VM with
# POSTGRES= first, then on the data VM with RABBITMQ= (terraform output data_reset_command).
set -eu

COMPOSE=${COMPOSE:-docker compose}
RABBITMQ=${RABBITMQ-$COMPOSE}
POSTGRES=${POSTGRES-$COMPOSE}
DATABASES=${DATABASES:-accounts posts reports moderation}

# Purge first, so no queued message recreates rows after the truncate.
if [ -n "$RABBITMQ" ]; then
  queues=$($RABBITMQ exec -T rabbitmq rabbitmqctl -q list_queues name | tail -n +2 || true)
  for queue in $queues; do
    $RABBITMQ exec -T rabbitmq rabbitmqctl -q purge_queue "$queue" >/dev/null
  done
  echo "purged $(echo "$queues" | grep -c . || true) queues"
fi

[ -n "$POSTGRES" ] || exit 0
for database in $DATABASES; do
  # One TRUNCATE per database; it waits up to 30 s for running transactions, then fails.
  $POSTGRES exec -T postgres psql -v ON_ERROR_STOP=1 -U forum -d "$database" -qAt <<'SQL'
SET lock_timeout = '30s';
DO $$
DECLARE tables text;
BEGIN
  SELECT string_agg(format('%I.%I', schemaname, tablename), ', ') INTO tables
  FROM pg_tables
  WHERE (schemaname = 'public' AND tablename <> '__EFMigrationsHistory')
     OR (schemaname = 'wolverine' AND tablename IN (
          'wolverine_incoming_envelopes', 'wolverine_outgoing_envelopes',
          'wolverine_dead_letters', 'wolverine_dead_letter_history',
          'wolverine_deduplicated_responses', 'wolverine_deduplication_hashed'));
  IF tables IS NOT NULL THEN
    EXECUTE 'TRUNCATE ' || tables;
  END IF;
END
$$;
SQL
  echo "emptied $database"
done
