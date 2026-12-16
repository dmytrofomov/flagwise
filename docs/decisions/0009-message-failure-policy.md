# ADR 0009 Â· Retry handler failures by kind

**Accepted.** Wolverine retries a failed handler according to why it failed, not with one schedule for every exception. A database outage or an event that has not arrived yet no longer sends a message to dead-letter storage within a second.

## Context

All handler failures used to share one policy: retries after 100 ms and 500 ms, then dead-letter storage. The whole schedule lasted about 0.6 s.

- A PostgreSQL failover, a PgBouncer restart or a full connection pool lasts longer than that. Every message in flight was dead-lettered and waited for manual replay.
- The [reconciler](../../src/Services/Reports/Reports.Api/Features/ReconcileReports/ReportReconciler.cs) re-announces only pending reports and unanswered thresholds. A lost `UserCreated`, `PostCreated` or block event left a projection permanently stale.
- Posts and Reports publish independently. Moderation can receive an assessment request before the `PostCreated` it depends on. That ordinary race was handled as a failure.

## Decision

[`MessageFailures.Classify`](../../src/BuildingBlocks/Messaging/MessageFailure.cs) maps an exception to one case of the `MessageFailure` union. [`MessageRetryOptions`](../../src/BuildingBlocks/Messaging/MessageRetryOptions.cs) gives each case its own Wolverine rule.

| Kind | Recognised by | Default schedule | Then |
| --- | --- | --- | --- |
| Transient | `PostgresException` in class `08`, `40001`, `40P01`, `53300`, `57P01`, `57P02`, `57P03`; `NpgsqlException.IsTransient`; `TimeoutException` anywhere in the inner chain | Inline 100 ms and 1 s, then scheduled 5 s, 30 s, 2 min, 10 min, 30 min | Dead letter |
| Projection not ready | `ProjectionNotReadyException` | Scheduled 1 s, 5 s, 30 s, 2 min, 10 min | Dead letter |
| Rejected | `MessageRejectedException` | None | Dead letter |
| Unknown | Anything else | Inline 100 ms and 500 ms | Dead letter |

- `Messaging:Retry:Inline`, `:Transient` and `:NotReady` override the delays. A configured list replaces its default. Start-up fails on an empty list or a non-positive delay.
- Scheduled retries wait in the durable inbox and do not hold the listener. Inline retries do, so they stay short.
- Unknown failures keep the old short schedule. They are usually defects, and waiting would hide them.
- Exception messages carry identifiers and fixed text only, never post or report text.

### Failures inside a batch

Moderation handles submissions, Reports verdicts, and Accounts threshold requests in batches, one transaction each. One message must not decide the fate of the others:

- **Rejected** messages are left out of the transaction. After it commits, only they go to dead-letter storage (`ApplyItemException.DeadLetterAndAckOthers`).
- **`AssessmentsRequested`** and **`ReportsAssessed`** carry up to 100 items. If one is rejected, the others in it are applied and the whole message goes to dead-letter storage. Replaying it is safe because registration and verdicts are idempotent.
- **Projection not ready** reports move to the durable local message `AssessReportLater` in the same transaction. Each then retries alone on the schedule above.
- **Transient** and **unknown** failures roll back and retry the whole batch. Handlers are idempotent, so repeating it is safe.

### Contradictory items

Group moderated requests by report ID before registration. All copies must agree on post and author. A different trace on a retry is harmless. Group recognized verdicts by report ID before applying them. Different verdicts or assessment metadata in one group poison all envelopes carrying that conflict, regardless of item order. Other IDs still commit.

Across batches, the conditional PostgreSQL update decides which assessment leaves pending. A second query only for skipped IDs compares the stored result after any concurrent winner commits. Exact replays succeed. Missing reports, wrong authors and inconsistent final assessments go to dead-letter storage. A replay cannot overwrite the committed result.

### Why a union

C# 15 unions make the set of kinds closed. A `switch` over `MessageFailure` that misses a kind does not compile under `TreatWarningsAsErrors`. Wolverine still selects rules by exception, so handlers keep throwing exceptions. The union is the one place that turns them into a retry decision.

### Why not a saga

A Wolverine saga runs under the same failure rules. A saga handler that fails, or its timeout message, would be dead-lettered just as quickly. The problem is delivery during failures, not workflow state. A saga for the report lifecycle could replace reconciler polling later. That needs its own decision.

## Verification

- [MessageFailureTests](../../tests/ForumReports.Tests/MessageFailureTests.cs) classify provider, EF-wrapped and custom exceptions and check option binding.
- The [broker tests](../../tests/ForumReports.BrokerTests/BrokerTests.cs) count attempts for each kind against RabbitMQ and PostgreSQL. They check recovery before the last slot, dead-lettering after it, and that the listener keeps working.
- [ModerationTests](../../tests/ForumReports.Tests/ModerationTests.cs) assess a report that arrives before its post once the post is known.

## Consequences

- A message can now wait about 45 minutes before it is dead-lettered. Watch inbox age as well as dead letters.
- If PostgreSQL itself is down, a scheduled retry cannot be stored either. The envelope then stays in the durable inbox for recovery. Rehearse this in a staging recovery drill.
- Dead letters still need manual replay. See [message recovery](../operations.md#message-batches) for the limits of automatic repair and [FW-08](../improvement-plan.md#sprint-2--messaging-and-recovery) for planned tooling.
