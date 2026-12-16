# Reporting policy

These rules describe the running system. [Moderation rules](forum-rules.md) define what counts as a violation. [System design](system-design.md) explains how the services enforce the policy.

## Submission

| Rule | Behavior |
| --- | --- |
| A1 | A report contains `postId` and `reason`. Reports derives the author from its local post projection. |
| A2â€“A3 | One report per reporter and author, across all posts. A duplicate returns `409` and the existing report ID. Rejection still reserves the pair. |
| A4â€“A6 | A trimmed reason must contain 1â€“500 characters by default. Self-reports return `400`. Reports cannot be edited or withdrawn. |
| A7 | Compose enables `Reporting:RequireModeration`. Reports start as `pending`. Only a transition to `valid` counts. A `rejected` report contributes zero. With moderation disabled, the default outside Compose, submission counts immediately and sends no assessment request. |
| A8 | Unknown callers get `401`, unknown posts get `404`. A new account or post may take a moment to propagate. The support summary requires `X-Role: Support` or returns `403`. It lists up to 200 reports in creation order. The counter covers all valid reports. |
| A9 | A trimmed post must contain 1â€“5,000 characters. |
| A10 | Each Reports replica bounds both submission queues. A full queue returns `503` with `Retry-After: 1` before the write starts. A disconnected caller's started write can still commit. |

## Blocking

- **B1.** The default `Reporting:BlockThreshold` is five distinct valid reporters. Only the increment that reaches the threshold triggers the initial request.
- **B2â€“B4.** A blocked user cannot post or report (`403`). Reads and existing posts remain available. Blocks are permanent. There is no appeal or unblock endpoint.
- **B5â€“B6.** Other users can still report a blocked author. Earlier votes still count if the reporter is later blocked.
- **B7.** Blocking is eventually consistent. A `201` confirms submission. Writes can still succeed until each service receives `UsersBlocked`. Accounts republishes the block with the original time whenever Reports repeats the threshold request.

## Operating assumptions

- Reports retries pending rows in order of last announcement, using creation time until the first retry and ID to break ties.
- Within one handler batch, incompatible post or author bindings for the same moderated report, or different recognized assessments for one report, are isolated together. Reports rejects an assessment for a missing report, wrong author or conflicting final result. Exact replays do not count twice. See [ADR 0009](decisions/0009-message-failure-policy.md).
- [Readiness](operations.md#health-and-shutdown) requires PostgreSQL and RabbitMQ. Liveness is local. During shutdown, reject new work and recover interrupted assessments by lease expiry.
- **P1â€“P2, P6.** The four APIs trust `X-User-Id` and the support role header. There is no gateway. Use private ports and synthetic data.
- **P3â€“P4.** Each service owns a PostgreSQL 18 database and login. A separate `migrate` job prepares EF and Wolverine storage before startup. Sample accounts require an explicit `seed` command. Unique constraints, conditional writes and atomic increments protect against races under READ COMMITTED. Store timestamps in UTC.
- **P5, P7â€“P8.** [Wolverine](decisions/0003-ef-core-and-sql.md) delivers through durable inboxes, transactional outboxes and RabbitMQ quorum queues. [Failure kind](decisions/0009-message-failure-policy.md) decides the retries. Transient database faults retry for about 45 minutes and a missing projection record for about 13 minutes. A rejected message goes straight to PostgreSQL dead-letter storage, an unclassified failure after three attempts. Reports checks every 15 seconds for pending reports and unanswered thresholds older than one minute. Replicas share a retry timestamp per record. Only one can schedule the next retry in that interval. Business operations remain idempotent across different message IDs.
- **P9â€“P10.** Offline moderation covers structural rules only. Each instance assesses up to `Moderation:Worker:Concurrency` posts at once (default 2) outside transactions. Registration and completion lock the same post. Only the current unexpired lease may commit. The cache key includes the post, rules version and configuration fingerprint. Replays use the original binding. [Drain jobs](operations.md#inference-and-recovery) before switching configurations.
