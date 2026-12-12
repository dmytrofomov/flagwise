# Operating Flagwise

## Recover after replacing a local database container

`GET /health` checks the HTTP process only. If Compose replaces PostgreSQL while the APIs stay running, a write can fail with `57P01` on an old connection. Check `docker compose ps` and the API logs. Once PostgreSQL and RabbitMQ are healthy, recreate just the APIs to open fresh connections.

```sh
docker compose up -d --force-recreate --no-deps accounts posts reports moderation
```

This leaves the data services and volumes in place. Verify writes with the [demo](../demo.ps1) on an isolated local stack.

## Upgrade a database

Each API applies its own [EF Core migrations](../tools/Schema/Factories.cs) before starting consumers. The local stack runs one instance per service. Schedule a maintenance window for upgrades that change tables. A database upgrade is independent of broker topology.

This baseline requires empty service databases and new queues. Each service has one EF migration for business tables and indexes. Wolverine provisions its own `wolverine` schema in the same database. The owning role needs permission to create schemas and tables. EF tracks application migrations in `__EFMigrationsHistory`.

Keep applied migrations immutable. Back up the databases, rehearse new migrations on restored copies and verify pending outbox messages, reports and cached decisions. Drain jobs before changing the assessment configuration. Prefer forward fixes and check schema compatibility before rolling back binaries.

To add a migration, use the .NET 11 SDK and restore the repository's EF Core CLI from the repository root. Replace the service and migration name as appropriate.

```sh
dotnet tool restore
dotnet ef migrations add ExampleChange --project src/Services/Moderation/Moderation.Api --startup-project tools/Schema --context ModerationDbContext
dotnet test ForumReports.slnx --filter FullyQualifiedName~MigrationTests
```

The design-time project keeps EF scaffolding dependencies out of the service images. Review the generated SQL, especially removals and default values. The [migration tests](../tests/ForumReports.Tests/MigrationTests.cs) start from empty databases, verify the model snapshot and restart each context. [Broker tests](../tests/ForumReports.BrokerTests/BrokerTests.cs) verify that committed outgoing envelopes survive a restart before the first flush.

## Messaging and recovery

[Wolverine](decisions/0003-ef-core-and-sql.md) routes events to `flagwise.accounts.events`, `flagwise.posts.events`, `flagwise.reports.events` and `flagwise.moderation.events`. Inspect queue depth and consumer counts in RabbitMQ. Check the owning service database for pending sends and failed handlers.

```sql
SELECT count(*) AS pending_sends FROM wolverine.wolverine_outgoing_envelopes;
SELECT count(*) AS failed_handlers FROM wolverine.wolverine_dead_letters;
```

Wolverine retries failed handlers twice before storing a dead letter. Restore connectivity or fix the handler before replaying a message. Check the business outcome first. Reports may already have re-announced an unanswered threshold or stale report. Restrict access to stored envelopes because they can contain user text. Avoid copying message bodies into logs or tickets.

## Inference and recovery

The durable inbox owns broker acknowledgement. Check [assessment jobs](decisions/0002-moderation.md) separately. Each of the two [worker loops](../src/Services/Moderation/Moderation.Api/AssessmentWorker.cs) claims one job at a time. The lease lasts the greater of 60 seconds and the configured model timeout plus 30 seconds.

A provider failure leaves the report pending. Retries wait 2, 4, 8, 16, 32 and then 60 seconds between attempts. Retries continue until success or operator intervention. Repeated calls can incur charges. Stop Moderation if a provider is persistently failing. An interrupted attempt becomes eligible after its lease expires. A late answer from an expired owner cannot replace the winning verdict.

Inspect outstanding work in the Moderation database without selecting post content.

```sql
SELECT "ConfigurationId", count(*) AS "Jobs", max("Attempts") AS "MaxAttempts",
       min("AvailableAtUtc") AS "NextEligible"
FROM "Jobs"
GROUP BY "ConfigurationId";
```

Before a model, endpoint, prompt, rules or policy switch, pause incoming reports and drain both the broker queue and `Jobs`. A startup check rejects pending jobs from another configuration. Restore the original image and settings to finish them. Credentials and timeouts can rotate independently. Pin model snapshots because the fingerprint cannot detect a provider changing a moving alias.

## Observe delivery and latency

Export is disabled by default. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to a trusted OTLP/gRPC collector reachable from the containers and recreate the APIs. Use TLS outside an isolated network. The stack does not provision a collector. Services use the names `flagwise.accounts`, `flagwise.posts`, `flagwise.reports` and `flagwise.moderation`.

Run [the demo](../demo.ps1) and inspect the fifth accepted report. Follow `report.submit`, the Wolverine handler for `ReportSubmitted`, `moderation.reply`, `assessment.apply` and `account.block`. A cache miss adds `moderation.assess` to one participating report trace. Outbox rows and RabbitMQ headers carry W3C `traceparent`. Reconciliation may start a new trace.

| Instrument | Interpretation |
| --- | --- |
| `moderation.duration`, `moderation.failures`, `moderation.retries`, `moderation.cache_hits` | Provider or offline duration in seconds, unsuccessful calls, reclaimed attempts and cache reuse |
| `reports.pending.age` | Age in seconds of the oldest pending report at reconciliation time |
| `reports.threshold_to_block` | Seconds from the latest threshold announcement to the Accounts block timestamp, subject to clock skew |

With export enabled, all explicit Flagwise spans are sampled, including when a parent HTTP request was unsampled. Account for volume when sizing the collector. Keep posts, reasons, credentials and provider bodies out of telemetry. The [worker tests](../tests/ForumReports.Tests/AssessmentJobTests.cs) exercise a slow assessor, restart, stale results and trace continuity without external network access.
