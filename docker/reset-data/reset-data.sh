#!/bin/sh
# Empties every service database and broker queue while the services keep running (ADR 0010).
# Keeps the schema, EF migration history and Wolverine's node, assignment and control tables,
# so no service restarts or loses leadership. In-flight messages are lost.
#
#   COMPOSE   compose command for the data containers (default "docker compose")
#   DATABASES service databases to empty (default "accounts posts reports moderation")
set -eu

COMPOSE=${COMPOSE:-docker compose}
DATABASES=${DATABASES:-accounts posts reports moderation}

# Purge first, so no queued message recreates rows after the truncate.
queues=$($COMPOSE exec -T rabbitmq rabbitmqctl -q list_queues name | tail -n +2 || true)
for queue in $queues; do
  $COMPOSE exec -T rabbitmq rabbitmqctl -q purge_queue "$queue" >/dev/null
done
echo "purged $(echo "$queues" | grep -c . || true) queues"

for database in $DATABASES; do
  # One TRUNCATE per database; it waits up to 30 s for running transactions, then fails.
  $COMPOSE exec -T postgres psql -v ON_ERROR_STOP=1 -U forum -d "$database" -qAt <<'SQL'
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
