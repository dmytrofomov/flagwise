# ADR 0008 · Connection pooling with PgBouncer and direct Wolverine storage

**Accepted.** EF Core traffic goes through PgBouncer in transaction mode. Wolverine storage and migrations connect to PostgreSQL directly. Wolverine stays the messaging library. This prepares the [replica model of ADR 0007](0007-horizontal-scaling.md) without changing service code beyond one connection setting.

## Context

The first private staging run on one `e2-medium` VM (December 2026) showed that connections, not CPU, failed first under concurrency:

- With no pool limits, the idle stack held 71 of PostgreSQL's 100 connections. Posts alone held 36.
- About 30 concurrent requests exhausted the rest. Accounts then returned `500` with `53300: remaining connection slots are reserved`.
- Each replica multiplies its pools, so the limit would fall further as replicas are added.

With connections bounded, the same VM sustained about 30 reports per second in the offline assessor mode before CPU saturated. The [step-up load test](../../tests/load/README.md#step-up-capacity) records the method and numbers.

## Decision

| Connection | Setting | Target | Pool |
| --- | --- | --- | --- |
| EF Core, including outbox envelopes written in EF transactions | `ConnectionStrings:Db` | PgBouncer, `pool_mode = transaction` | Npgsql `Maximum Pool Size=50`, `No Reset On Close=true`, `Max Auto Prepare=100`, `Auto Prepare Min Usages=2` |
| Wolverine's own storage access: node agents, leadership, envelope recovery | `ConnectionStrings:Durability` | PostgreSQL directly | Npgsql `Maximum Pool Size=10`, `No Reset On Close=true` |
| `migrate` jobs | `ConnectionStrings:Db` of the job | PostgreSQL directly | default |

[`MessagingExtensions.DurabilityConnection`](../../src/BuildingBlocks/Messaging/MessagingExtensions.cs) falls back to `Db` when `Durability` is absent, so tests and single-connection hosts keep working. Each connection string sets `Application Name` to `<service>-ef` or `<service>-durability` for `pg_stat_activity`.

[PgBouncer](../../docker/pgbouncer) is built from Debian's package on the official `debian:trixie-slim` image and runs as a non-root user. It generates its configuration at start-up, authenticates with SCRAM from a user list built from the existing `<ROLE>_DB_PASSWORD` variables, keeps `default_pool_size = 10` per database and role, and supports protocol-level prepared statements. PostgreSQL allows 200 connections locally and 320 on staging.

One PgBouncer process uses at most one CPU core. `PGBOUNCER_PROCESSES` (default 1) starts several on the same port. Pool size and client limits apply to each process, so multiply the pools in the budget below. Staging runs two with pools of 12, and the [local scale stack](../../tests/load/scale.yml) uses several.

### Why Wolverine bypasses PgBouncer

Transaction pooling can hand a client a different server connection between transactions. Session state is lost or leaks to another client: `SET` without `LOCAL`, `LISTEN`/`NOTIFY`, temporary tables, `WITH HOLD` cursors and session advisory locks.

`Wolverine.Postgresql` 7.0.1 holds a long-lived connection named `wolverine-advisory-lock:WolverineEnvelopeStorage` and takes `pg_try_advisory_lock` on it to elect the node that runs storage agents. Through transaction pooling, an unlock could reach a server connection that never held the lock, or two nodes could believe they lead. A direct connection keeps the lock bound to the process that owns it.

Our own SQL needs no session state. Job claims use `FOR UPDATE SKIP LOCKED`, completion locks posts with `FOR UPDATE`, and counting uses `ON CONFLICT DO UPDATE`, all inside transactions.

### Why the durability connection skips the reset

By default Npgsql runs `DISCARD ALL` when a pooled connection is used again. Wolverine opens one for almost every storage call, so under load `DISCARD ALL` was the most frequent statement in the Reports database. `No Reset On Close=true` removes it. The reset also releases forgotten advisory locks; without it, a lock that Wolverine fails to release stays until the pooled connection closes, and another node cannot take over leadership until then. Wolverine 7.0.1 releases its locks explicitly, and a [test](../../tests/ForumReports.Tests/ConnectionSplitTests.cs) checks that none remains after a host stops. Check this again when upgrading Wolverine.

### Why we keep Wolverine

Any transactional outbox with a durable inbox (MassTransit, NServiceBus or our own) must elect a dispatcher, recover a crashed node's envelopes and deduplicate deliveries through the database. Replacing Wolverine would rewrite messaging and its broker and scale tests and still need a direct or session-pooled connection. The measured limits came from unbounded pools and one VM's CPU, not from Wolverine. Revisit only if direct Wolverine connections exceed the budget below at the required replica count.

## Rules

1. Code that uses `ConnectionStrings:Db` must not rely on session state. Use transaction-scoped locks (`pg_advisory_xact_lock`, `FOR UPDATE`) and `SET LOCAL`.
2. Migrations, administration and anything needing a session connect directly.
3. Raw SQL that returns rows through EF names its columns. EF statements are prepared automatically, and PostgreSQL rejects a prepared `SELECT *` or `RETURNING *` with `cached plan must not change result type` once a migration adds a column.
4. Budget server connections per PostgreSQL instance before raising replica limits:

   `PgBouncer pools (databases × roles × default_pool_size × processes) + (max replicas + rollout surge) × Σ durability pools + migrations + superuser reserve ≤ max_connections`

   Each replica set adds four durability pools of ten and four advisory-lock connections: `4 × pool size × processes + (replicas + surge) × 44 + reserve`. On staging, three VMs, one surge VM and a reserve of 30 need 302 of 320 ([ADR 0011](0011-staging-autoscaling.md)).

## Verification

- [ConnectionSplitTests](../../tests/ForumReports.Tests/ConnectionSplitTests.cs) fails if any advisory lock is held on the EF connection or remains after the host stops.
- [JobLeaseTests](../../tests/ForumReports.Tests/JobLeaseTests.cs) adds columns under prepared moderation statements and runs them again.
- The [scale test](../../tests/ForumReports.BrokerTests/Scale/ScaleTests.cs) runs several API processes with EF through PgBouncer when `Postgres__PooledConnectionString` is set. CI sets it.
- [Terraform tests](../../terraform/app/release.tftest.hcl) require pooled EF and direct durability and migration connections in the staging Compose file.

## Consequences

- PgBouncer is one more hop and, on one VM, shares that VM's fate with PostgreSQL. Before services run on several hosts, run at least two PgBouncer instances behind an internal load balancer, or compare a managed pooler such as Cloud SQL's, keeping Wolverine direct.
- Client pools no longer reserve server connections, so scale-out adds cheap client connections to PgBouncer and only the small durability pools to PostgreSQL.
- Pool sizes are starting values. Measure durability pool waits and PgBouncer queueing under sustained load before autoscaling.

## Follow-up

- Fixed: the moderation worker logged `Assessment worker failed (InvalidOperationException)` under load because one claim could lease several jobs. The claim now selects its row in a materialized CTE ([step-up results](../../tests/load/README.md#step-up-capacity)).
- Repeat the step-up test with replicas on separate hosts to find the next bottleneck.
