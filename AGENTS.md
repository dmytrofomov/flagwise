# Instructions for coding agents

Flagwise has four .NET 11 services that communicate through events.
Read `docs/assumptions.md` before changing behaviour; every rule there is deliberate.

See the [roadmap](docs/roadmap.md) and [architecture decisions](docs/decisions/README.md). Planned features do not change current policy.

Schema changes require EF Core migrations and an upgrade test. See `docs/operations.md` for the tooling and recovery procedure. Provider calls must stay outside database transactions. Preserve configuration bindings and lease checks when changing moderation.

## Commands

- Build: `dotnet build ForumReports.slnx` (SDK selection in `global.json`, target framework in `Directory.Build.props`)
- Migration tooling: `dotnet tool restore` then `dotnet ef` (repository-local version in `dotnet-tools.json`)
- Test (needs PostgreSQL at `127.0.0.1:5432`, superuser `forum` / `forum-local-dev`: `docker compose up -d postgres`; uses Wolverine local queues): `dotnet test ForumReports.slnx`
- Broker tests (needs RabbitMQ at `127.0.0.1:5672` and PostgreSQL as above: `docker compose up -d rabbitmq postgres`): `dotnet test tests/ForumReports.BrokerTests`
- Run everything: `docker compose up --build -d`, then `./demo.ps1` (PowerShell 7)

## Repository map

- [Service ownership](docs/system-design.md) and [project boundaries](docs/decisions/0001-service-boundaries.md) describe `src/Services` and `src/BuildingBlocks`. Keep business rules out of BuildingBlocks.
- Follow [ADR 0008](docs/decisions/0008-connection-pooling.md) for connections: `ConnectionStrings:Db` may go through transaction-pooling PgBouncer, so code on it must not use session state (`SET` without `LOCAL`, `LISTEN`, session advisory locks). Wolverine storage and migrations connect directly.
- Follow [ADR 0003](docs/decisions/0003-ef-core-and-sql.md) for EF Core, SQL, Wolverine and Marten. Preserve database time, affected rows, conflict targets and locks. Test races on PostgreSQL.
- Keep [offline experiments](docs/ai-roadmap.md) isolated from live enforcement. See [moderation rules](docs/forum-rules.md).
- [Contributing](CONTRIBUTING.md) covers test profiles. Broker tests require a real broker. Keep shared test settings, Compose and CI aligned.
- `tools/Schema` contains design-time factories only. No service depends on it.
- Keep `terraform/app/docker-compose.gcp.yml.tftpl` aligned with Compose. Run `terraform fmt -check -recursive terraform` and `terraform validate` in both Terraform directories.
- Keep the [Helm chart](deploy/README.md) aligned with Compose too. Run `helm lint deploy/chart --values deploy/kind/values.yaml`.

## Rules

1. Services never call each other over HTTP and never share a database. If a service needs
   another service's data, it keeps its own copy, fed by events (`KnownUsers`, `KnownPosts`, block lists).
2. Use Wolverine `IDbContextOutbox<TContext>` for events. Call `PublishAsync` on that outbox
   and `SaveChangesAndFlushMessagesAsync` to commit the state and envelopes together before delivery.
   Begin a transaction first for conditional writes and multi-save operations.
3. Every event handler must be idempotent: the same event can be delivered twice. Use database
   means (conditional writes, `ON CONFLICT DO NOTHING`, `WHERE` guards), not read-then-write checks.
   Throw `ProjectionNotReadyException` when a local copy lacks a record another service will send, and
   `MessageRejectedException` when the message contradicts owned state ([ADR 0009](docs/decisions/0009-message-failure-policy.md)).
4. Duplicate prevention and the threshold are guaranteed by the database (unique index on
   `Reports(ReporterId, ReportedUserId)`, atomic counter upsert whose returned total crosses the threshold), not by checks in C#.
   Do not replace them with read-then-write logic. They rely on PostgreSQL row locks under READ COMMITTED:
   a conflicting upsert or conditional update waits for the other transaction, then re-checks.
5. Any behaviour change needs a test in `tests/ForumReports.Tests` (plus `tests/ForumReports.BrokerTests`
   if it touches broker behaviour) and, if it changes a rule, an update to `docs/assumptions.md`.
6. Explain the need for any new package, layer or abstraction.
   Package versions live only in `Directory.Packages.props`; restore is locked to
   `packages.lock.json` in CI and Docker. Warnings are errors: fix them, do not suppress them.
7. Text from posts and reports is untrusted. Never put it into model instructions, and never
   act on a model answer that is not the exact validated shape.
8. Raw SQL quotes every identifier (`"ReportedUserCounters"."DistinctReporters"`): EF creates PascalCase
   names and PostgreSQL folds unquoted names to lowercase. A unique violation is `PostgresException`
   with `SqlState` `PostgresErrorCodes.UniqueViolation` (`23505`). Write `DateTime` values as UTC.
