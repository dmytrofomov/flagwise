# System design

Flagwise runs four independent .NET services. Each [service directory](../src/Services) pairs a `*.Core` library for policy with a `*.Api` host for HTTP, persistence and messaging. Services exchange [six events](../src/BuildingBlocks/Contracts/Events.cs) through Wolverine and RabbitMQ. Each owns a PostgreSQL database and login. EF traffic reaches PostgreSQL through PgBouncer; Wolverine storage and migrations connect directly ([ADR 0008](decisions/0008-connection-pooling.md)).

| Service | Owns | Local copies |
| --- | --- | --- |
| [Accounts](../src/Services/Accounts) | Users and permanent blocks | None |
| [Posts](../src/Services/Posts) | Posts | Known users and blocked authors |
| [Reports](../src/Services/Reports) | Reports, distinct counts and threshold announcements | Known users, post authors and blocked users |
| [Moderation](../src/Services/Moderation) | Rules, report bindings, jobs and cached decisions | Post text and author IDs |

## Where consistency matters

1. **Submission.** [ReportService](../src/Services/Reports/Reports.Core/ReportService.cs) derives the author from the post. Concurrent requests are [written in groups](../src/Services/Reports/Reports.Api/Features/SubmitReport/ReportSubmissionStore.cs), and a unique index on reporter and author resolves conflicts between them. A rejected report still reserves the pair. Only pending reports emit [assessment requests](operations.md#message-batches).
2. **Assessment.** [Registration](../src/Services/Moderation/Moderation.Api/EventHandlers.cs) locks the post briefly to coordinate with completion. A cache miss creates one job per post and configuration. The [worker](../src/Services/Moderation/Moderation.Api/AssessmentWorker.cs) claims jobs up to the concurrency limit. The [processor](../src/Services/Moderation/Moderation.Api/AssessmentProcessor.cs) calls the assessor outside the transaction. Only the current lease owner can commit a result and replies.
3. **Counting.** [ApplyAssessments](../src/Services/Reports/Reports.Api/Features/ApplyAssessment/ApplyAssessment.cs) changes only a pending report. A valid transition increments the [counter](../src/Services/Reports/Reports.Api/ReportCounting.cs) in the same transaction. Verdicts are applied in batches. Only the increment that crosses the threshold emits the initial block request.
4. **Blocking.** [Accounts](../src/Services/Accounts/Accounts.Api/BlockUserOnThresholdReached.cs) changes each unblocked user once and publishes `UsersBlocked`. A repeated request for a blocked user publishes it again with the original time, so a lost event reaches Reports on the next retry. Posts and Reports enforce the block when their projections update.

## Failure and recovery

| Failure | Recovery | Evidence |
| --- | --- | --- |
| Producer stops after commit | Wolverine recovers stored envelopes | [Broker tests](../tests/ForumReports.BrokerTests/BrokerTests.cs) |
| The same event arrives twice | Inbox deduplication and conditional database writes | [Idempotency tests](../tests/ForumReports.Tests/IdempotencyTests.cs) |
| Provider fails or a worker stops | Backoff and expiring leases allow another attempt | [Job tests](../tests/ForumReports.Tests/AssessmentJobTests.cs) |
| A report stays pending or a threshold goes unanswered | Reports replicas schedule one retry per overdue record and interval | [Reconciler tests](../tests/ForumReports.Tests/ReconcilerTests.cs) |

## Limits

The demo runs one instance per service. The [scale test](../tests/ForumReports.BrokerTests/Scale/ScaleTests.cs) exercises two replicas and worker recovery. Private staging sustains [2300 reports per second](capacity.md) with the offline rules. A multi-zone deployment and a remote model remain unmeasured.

Local projections trade immediate consistency for independent service availability. A blocked user can still write briefly. Five reports on one post can amplify a single wrong decision. The system has no appeal or unblock workflow.

See the [architecture decisions](decisions/README.md) for alternatives, [operations](operations.md) for recovery and the [roadmap](roadmap.md) for planned changes.
