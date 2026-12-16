# Operating Flagwise

## Health and shutdown

All four APIs expose the same uncached probes. Use `GET /health/ready` for traffic routing and deployment checks.

| Probe | HTTP 200 means |
| --- | --- |
| `/health/startup` | Host initialization has completed. Before the listener opens, connections can fail. |
| `/health/live` | The HTTP process can respond. The legacy `/health` also returns the service name. |
| `/health/ready` | The host is running, EF migrations are current, Wolverine storage is provisioned and its RabbitMQ transport is healthy. |

Readiness returns `503` during startup, shutdown or dependency failure. Each dependency check has a three-second timeout. The external model is outside the readiness check because assessment runs asynchronously. Direct callers can still reach a running API during a dependency outage. Route through a readiness-aware load balancer to withdraw traffic.

On `SIGTERM`, reject new work and stop polling. Allow active HTTP requests to drain. Moderation gives claimed assessments ten seconds to finish. Interrupted jobs become eligible after lease expiry. The host has a 30-second shutdown budget and Compose allows 40 seconds before forceful termination.

## Recover after replacing a local database container

If Compose replaces PostgreSQL while the APIs stay running, a write can fail with `57P01` on an old connection. Check `docker compose ps` and the API logs. If readiness fails to recover after PostgreSQL and RabbitMQ are healthy, recreate just the APIs to open fresh connections.

```sh
docker compose up -d --force-recreate --no-deps accounts posts reports moderation
```

This leaves the data services and volumes in place. Verify writes with the [demo](../demo.ps1) on an isolated local stack.

## Connection pooling

EF connections go through PgBouncer in transaction mode. Wolverine storage (`ConnectionStrings__Durability`) and `migrate` jobs connect to PostgreSQL directly ([ADR 0008](decisions/0008-connection-pooling.md)). Never route those through PgBouncer: Wolverine holds session advisory locks.

Inspect connections by application name. Expect `<service>-ef` from PgBouncer, `<service>-durability` and one `wolverine-advisory-lock:â€¦` per service process.

```sh
docker compose exec postgres psql -U forum -d postgres -c "SELECT usename, application_name, count(*) FROM pg_stat_activity GROUP BY 1, 2 ORDER BY 1, 2"
```

If APIs return `53300` or wait on connections, compare the total with `max_connections` (200) and the [budget](decisions/0008-connection-pooling.md#rules). If PgBouncer restarts, readiness fails until it is healthy again. Restarting PgBouncer drops open transactions, which their callers retry or report as errors.

## Upgrade a database

Run an image without arguments or with `serve` to start the API. Use `--help` to list its commands. An unknown command exits with code 2.

The one-shot `migrate` command applies [EF Core migrations](../tools/Schema/Factories.cs) and prepares Wolverine storage in PostgreSQL without starting HTTP, consumers or workers. The migration role needs schema and table creation privileges. Compose uses the same database role for both processes today.

Local and Google Cloud Compose wait for each service's migration job to succeed before starting its API. Inspect `docker compose ps -a` and `docker compose logs accounts-migrate` if startup fails. On other platforms, run one migration job per service before deploying replicas. Serialize deployments that target the same database.

```sh
# With the images built and PostgreSQL running, repeat an individual migration.
docker compose run --rm --no-deps accounts migrate

# Optional demo data requires RabbitMQ and a migrated Accounts database.
docker compose run --rm --no-deps accounts seed
```

The seed skips existing IDs and names. Each new user and its `UserCreated` envelopes commit together. The API never seeds users. Schedule a maintenance window for incompatible upgrades.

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

Check the [retry schedule by failure kind](decisions/0009-message-failure-policy.md#decision) before intervening. Restore connectivity or fix the handler before replaying a message. Check the business outcome first. Reports may already have re-announced an unanswered threshold or stale report. Restrict access to stored envelopes because they can contain user text. Avoid copying message bodies into logs or tickets.

## Message batches

Reports, verdicts, threshold requests and blocks are handled in batches. `Messaging:Batch:Size` (default 100) and `:WaitMilliseconds` (20) decide when a batch closes. `:Parallel` (24) is how many run at once per instance. After its commit a batch publishes its replies one by one and waits for the broker each time, so too few parallel batches cap throughput while the CPU stays idle. Fuller batches cost less CPU but answer later at low rates, so staging waits 150 ms ([measurements](capacity.md#why-batches-mattered-most)).

Reports [groups concurrent submissions](../src/Services/Reports/Reports.Api/Features/SubmitReport/ReportSubmissionStore.cs) into one transaction. Requests arriving while all workers are busy form the next group without a timer.

Each of these envelopes carries up to 100 items.

| Message | Sent by | Received by | If it is lost |
| --- | --- | --- | --- |
| `AssessmentsRequested` | Reports | Moderation | Reports stay pending until the [reconciler](../src/Services/Reports/Reports.Api/Features/ReconcileReports/ReportReconciler.cs) asks again |
| `ReportsAssessed` | Moderation | Reports | The same |
| `UsersBlocked` | Accounts | Posts and Reports | Reports recovers by repeating the threshold. A block lost only by Posts needs a replay |

### Changing message formats

`AssessmentsRequested` replaces both `ReportSubmitted` and `ReportsSubmitted`. Both normal submission and reconciliation send the same format. Reporter IDs and reasons stay in Reports. The local deferred message also changed.

For an upgrade or rollback across this boundary, pause submissions and let the existing release finish pending reports, jobs, outboxes, queues and deferred inbox work. Resolve old dead letters with the matching release before replay. Stop both Reports and Moderation, replace them together and resume after readiness succeeds. A mixed rollout or single-service rollback across this change is incompatible. For older releases with individual verdicts or blocks, coordinate all four services.

## Inference and recovery

The durable inbox owns broker acknowledgement. Check [assessment jobs](decisions/0002-moderation.md) separately. The [worker](../src/Services/Moderation/Moderation.Api/AssessmentWorker.cs) claims as many due jobs as it has free slots; `Moderation:Worker:Concurrency` sets the slots per instance (default 2, at most 64) and so bounds concurrent provider calls. The lease lasts the greater of 60 seconds and the configured model timeout plus 30 seconds.

A provider failure leaves the report pending. Retries wait 2, 4, 8, 16, 32 and then 60 seconds between attempts. Retries continue until success or operator intervention. Repeated calls can incur charges. Stop Moderation if a provider is persistently failing. An interrupted attempt becomes eligible after its lease expires. A late answer from an expired owner cannot replace the winning verdict.

Inspect outstanding work in the Moderation database without selecting post content.

```sql
SELECT "ConfigurationId", count(*) AS "Jobs", max("Attempts") AS "MaxAttempts",
       min("AvailableAtUtc") AS "NextEligible"
FROM "Jobs"
GROUP BY "ConfigurationId";
```

Before a model, endpoint, prompt, rules or policy switch, pause incoming reports and drain both the broker queue and `Jobs`. A startup check rejects pending jobs from another configuration. Restore the original image and settings to finish them. Credentials and timeouts can rotate independently. Pin model snapshots because the fingerprint cannot detect a provider changing a moving alias.

## Submission capacity

Each Reports process accepts up to `Reporting:QueueCapacity` waiting items (default 1024) in each of the read and write queues. Active batches of up to 100 are additional. `Reporting:ReadWorkers` defaults to 2 and `Reporting:WriteWorkers` to 4, each in the range 1â€“64. A full queue rejects the request before insertion with HTTP 503. Wait at least the advertised second before retrying and spread retries in time. On shutdown the queues stop accepting new items and drain within the host shutdown budget.

Reports validates positive thresholds, reason limits, queue capacity and retry intervals at startup. A remote assessor requires an absolute HTTP(S) base URL and a nonempty model name. The model timeout must be a positive timer interval.

## Staging recovery

If a release misses the [load targets](capacity.md#targets), stop promotion. Withdraw unhealthy instances and limit new submissions at ingress. Return to the last verified fixed capacity and [compatible revisions](../terraform/README.md#roll-back-one-api). Suspend synthetic traffic there while recovering.

For a broker outage, expect readiness to fail while liveness stays healthy. Restore the broker and verify the oldest outbox age returns to zero, pending reports drain and projections agree before resuming traffic.

Private staging keeps no backups ([ADR 0010](decisions/0010-staging-data-host.md)); a lost data VM starts empty. For a lost disk or zone in an environment with backups, isolate the failed stack before restoring. Attach a snapshot clone to an isolated recovery VM with no production routes. Verify all four databases, Wolverine envelopes, persisted queues, sample verdicts and block projections. Record the last recovered commit and elapsed time before switching traffic. Daily snapshots alone cannot guarantee zero loss.

## Observe delivery and latency

Export is disabled by default. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to a trusted OTLP/gRPC collector reachable from the containers and recreate the APIs. Use TLS outside an isolated network. The stack does not provision a collector. Services use the names `flagwise.accounts`, `flagwise.posts`, `flagwise.reports` and `flagwise.moderation`.

Run [the demo](../demo.ps1) and inspect the fifth accepted report. Follow `report.submit`, the Wolverine handler for `AssessmentsRequested`, `moderation.reply`, `assessment.apply` and `account.block`. A cache miss adds `moderation.assess` to one participating report trace. Outbox rows and RabbitMQ headers carry W3C `traceparent`. Reconciliation may start a new trace.

| Instrument | Interpretation |
| --- | --- |
| `outbox.oldest.age` | Oldest outstanding Wolverine envelope in seconds, sampled every 15 s. Zero means empty. Use the maximum across replicas sharing a store. |
| `wolverine.messages.sent`, `wolverine.execution.failure`, `wolverine.dead_letter_queue` | Transport activity, failed executions and isolated messages. A send alone does not establish consumer success. |
| `reports.redrives` | Committed retries by `kind` (submission or threshold) |
| `reports.queue.depth`, `reports.queue.wait`, `reports.queue.rejected` | Waiting items, wait seconds for started work and refusals by `stage` (read or write) |
| `reports.batch.size`, `reports.batch.duration` | Items and elapsed seconds per batch by stage, including fallback time |
| `moderation.duration` | Assessor call seconds by `mode` (offline or provider) and `outcome` (success, failure or cancelled), excluding retry scheduling |
| `moderation.failures`, `moderation.retries`, `moderation.cache_hits` | Failed calls, reclaimed attempts and cache reuse |
| `reports.pending.age` | Age in seconds of the oldest pending report at reconciliation time |
| `reports.threshold_to_block` | Seconds from the latest threshold announcement to the Accounts block timestamp, subject to clock skew |

With export enabled, check `AgeSeconds` warnings for stalled outbox delivery (15 s) and pending reports past the retry deadline. Compare with publisher confirms, queue depth and dead letters. A missing sample can indicate a failed query. Check the outbox timestamp column after Wolverine upgrades. Reconciliation logs separate submissions and thresholds. Assessment logs include attempt, duration, outcome, backoff and lease loss. A successful call can still lose its lease.

With export enabled, all explicit Flagwise spans are sampled, including when a parent HTTP request was unsampled. Account for volume when sizing the collector. Keep posts, reasons, credentials and provider bodies out of telemetry. The [worker tests](../tests/ForumReports.Tests/AssessmentJobTests.cs) exercise a slow assessor, restart, stale results and trace continuity without external network access.
