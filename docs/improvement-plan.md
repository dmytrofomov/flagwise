# Flagwise engineering plan

Keep four independently deployed services, their Core and API projects, PostgreSQL ownership, Wolverine, RabbitMQ and all three deployment profiles. Use them to practise failure recovery and measure the cost of each improvement. [Roadmap](roadmap.md) tracks product goals. [Assumptions](assumptions.md) governs current behaviour.

P0 addresses correctness or unbounded degradation. P1 covers reliability and operations. P2 targets maintainability and measured efficiency. P3 covers larger experiments. Authentication is a prerequisite for real users regardless of sprint order.

## Sprint 1 Â· Correctness and resilience

| ID | Priority | Change | Acceptance evidence |
| --- | --- | --- | --- |
| FW-01 | P0 | Retry the least recently announced pending reports first | A backlog larger than a batch progresses even when old reports stay pending. Competing replicas claim each retry once. |
| FW-02 | P0 | Bound report admission and drain work on shutdown | Saturation returns 503 with Retry-After. Measure queue depth, wait, rejections and batch latency. Verify recovery after a database slowdown and rerun the [capacity test](capacity.md). |
| FW-03 | P0 | Isolate contradictory deliveries | Both permutations of a conflict produce the same result. Identical replays are harmless. PostgreSQL counts valid transitions once and RabbitMQ isolates poisoned envelopes. |
| FW-04 | P1 | Validate reporting and model settings at startup | Invalid limits and remote configurations fail early. HTTP errors show the configured reason limit. |
| FW-05 | P1 | Track the local PgBouncer image revision | A changed image rotates PgBouncer pods. Reinstalling an unchanged image preserves the pod template. |
| FW-06 | P1 | Verify the full GCP release | Every expected VM is healthy for each backend. Mixed and incomplete results fail. Exercise the private load balancer. |

### Verification status

All six changes are implemented locally. The initial sizing was 6â€“9 developer days for Sprint 1, 8â€“14 for Sprint 2, 8â€“13 for Sprint 3 and 7â€“13 for Sprint 4.

| Scope | Verified locally | Remaining evidence |
| --- | --- | --- |
| FW-01, FW-03, FW-04 | [Reconciliation](../tests/ForumReports.Tests/ReconcilerTests.cs), [both conflict orders](../tests/ForumReports.Tests/ModerationTests.cs), [RabbitMQ isolation](../tests/ForumReports.BrokerTests/BrokerTests.cs) and [startup validation](../tests/ForumReports.Tests/ReplicaStartupTests.cs) | Repeat on each regression run |
| FW-02 | [Blocked PostgreSQL reads, recovery and draining](../tests/ForumReports.Tests/AdmissionTests.cs) | Measure queue saturation and compare the ten-minute staging run with the previous baseline |
| FW-05 | Stable Helm pod template for the same revision and a changed template for a new image | Rebuild PgBouncer on Kind and verify the actual rollout under traffic |
| FW-06 | [Complete and incomplete backend lists](../tests/deployment/test_release.py) and workflow shell syntax | Verify a real GCP rollout with the load driver running |

## Sprint 2 Â· Messaging and recovery

- **FW-07 P1** Compare rendered Compose, Terraform and Helm settings in CI. Check database ownership, direct and pooled connections, image pairs and intentional profile differences.
- **FW-08 P1** Add audited dead-letter inspection and replay with a dry run. Recover a block lost only by Posts and repeat the replay safely.
- **FW-09 P1 · Implemented.** [AssessmentWorker](../src/Services/Moderation/Moderation.Api/AssessmentWorker.cs) schedules jobs. [AssessmentProcessor](../src/Services/Moderation/Moderation.Api/AssessmentProcessor.cs) handles one job per scope.
- **FW-10 P1** Classify provider errors, respect retry hints and measure retries. Test a stalled provider and invalid responses without automatic enforcement.
- **FW-11 P1 · Implemented locally.** Both producers use one compact envelope. Follow the [coordinated upgrade procedure](operations.md#changing-message-formats) before deployment or rollback.

## Sprint 3 Â· Observability and performance

- **FW-12 P1** Offer an optional local Collector, Prometheus and Grafana profile. Trace a report across batches and graph latency, saturation, delivery, jobs and blocks. Add trace and log storage as needed.
- **FW-14 P2** Resolve concurrent duplicate IDs in one query per batch. Verify order and simulate a failure after commit.
- **FW-15 P2** Compare query plans and write throughput on representative datasets. Keep only measured index wins with migrations and upgrade tests.
- **FW-16 P2** Limit individual retries to failures isolated to a particular input. Measure fallback frequency and test systemic errors.
- Repeat the load run with a popular author, bursts and slow inference. Publish latency, errors, backlog and final counts for each workload.

## Sprint 4 Â· Infrastructure and maintainability

- **FW-13 P2** Group related use cases consistently while preserving Core dependencies and service ownership.
- **FW-17 P2** Compare CPU scaling with due job count and oldest job age under provider quotas.
- **FW-18 P2** Measure peak PostgreSQL connections through simultaneous rollout, scale-out and PgBouncer replacement. Verify the chart budget against actual pool settings.
- **FW-19 P2** Test the full service isolation matrix, ingress sources and per-service RabbitMQ permissions including provisioning.
- **FW-20 P2** Measure CI durations before introducing path filters. Retain full regression before release.

## Subsequent experiments

- **FW-21 P3** Authenticate users, authorize support access, enforce TLS and rate limits before any real traffic.
- **FW-22 P3** Rehearse restore, failover, broker outages and projection repair. Record recovery time, lost data and remaining backlog.
- **FW-23 P3** Follow [ADR 0012](decisions/0012-kubernetes.md) and compare GKE with VM staging on throughput, tail latency, scale-out, recovery and cost per million reports.

## Completion criteria

Pair behaviour changes with tests. Exercise concurrency on PostgreSQL and broker changes on RabbitMQ. Preserve outbox atomicity, direct storage connections and provider calls outside transactions. Update policy and ADRs when rules change. Verify deployment profiles, document new dependencies and publish before/after measurements for optimizations. Distinguish local evidence from staging results.
