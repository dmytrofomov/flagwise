# ADR 0003 Â· Persistence and event delivery

**Accepted.** EF Core owns operational state. Wolverine owns message durability in the service's `wolverine` schema. A state change and its outgoing events must commit together, even when RabbitMQ is unavailable.

## Transaction boundary

1. Use the scoped `IDbContextOutbox<TContext>.DbContext`. Start an explicit transaction before conditional writes or intermediate saves.
2. Prefer LINQ projections, tracked inserts and conditional `ExecuteUpdateAsync` or `ExecuteDeleteAsync`. Set-based writes execute immediately. Check affected rows and avoid stale tracked entities.
3. Call `PublishAsync` on the outbox for successful changes. Finish with `SaveChangesAndFlushMessagesAsync`. Never flush after rollback. See [blocking](../../src/Services/Accounts/Accounts.Api/BlockUserOnThresholdReached.cs).

[Wolverine](../../src/BuildingBlocks/Messaging/MessagingExtensions.cs) provisions a durable RabbitMQ quorum queue per service with publisher confirms. [ForumTopology](../../src/BuildingBlocks/Messaging/ForumTopology.cs) routes copies to subscribers. The durable inbox can deduplicate an envelope, but distinct IDs can represent the same action. Enforce idempotency in PostgreSQL.

## Concurrency guarantees

Keep parameterized SQL with quoted identifiers in the owning DbContext or persistence operation when typed EF cannot preserve these guarantees under READ COMMITTED.

| Operation | Required behavior |
| --- | --- |
| Projection or job insert | `ON CONFLICT DO NOTHING` preserves the conflict target, existing lease and retry schedule. |
| [Count a reporter](../../src/Services/Reports/Reports.Api/ReportCounting.cs) | Both submission and delayed assessment use one `ON CONFLICT DO UPDATE ... RETURNING` increment. Enqueue the initial threshold event only when the [batch increment](../../src/Services/Reports/Reports.Api/Persistence/Counters.cs) crosses the threshold, including a jump past it. |
| [Claim work](../../src/Services/Moderation/Moderation.Api/Persistence/AssessmentJobs.cs) | `FOR UPDATE SKIP LOCKED` lets workers claim different jobs. Registration and completion lock the same post with `FOR UPDATE` so late reports receive a reply. |
| Retry or complete | Match the configuration and unexpired token. Retry uses database time. Completion checks `clock_timestamp()` after lock waits because transaction time can be stale. A zero-row delete produces no verdict or reply. |

Verify generated SQL, rollback, [lease expiry](../../tests/ForumReports.Tests/JobLeaseTests.cs) and [broker recovery](../../tests/ForumReports.BrokerTests/BrokerTests.cs). See [operations](../operations.md) for retries and dead letters.

## When to reconsider storage

Keep [evaluation runs](../ai-roadmap.md) in versioned files. If cross-run queries or concurrent writers become costly, compare files, EF Core JSONB and Marten on the same query, such as new R3 false positives. Measure latency, storage, schema changes and export reproducibility. Adopt Marten only for a demonstrated benefit, with a separate owner, schema and portable export.

Event sourcing requires a separate decision if appeals or audits need reconstruction. Integration events and outbox rows are incomplete histories. A pilot must handle conflicting reviews, versioning, retention and redaction, and replay without provider calls or enforcement. Preserve relational uniqueness and counting until a replacement proves both under concurrency.
