# Roadmap

**Next up — stage 3.** Provision a dedicated billing-enabled Google Cloud project and verify private staging. Offline ML experiments can proceed in parallel. See [system design](system-design.md) for what runs today.

## 1. Cloud portability and horizontal scaling

- [x] Move EF and Wolverine migrations into separate jobs and make demo seeding opt-in.
- [x] Test startup, readiness, liveness and graceful shutdown under the [deployment contract](decisions/0007-horizontal-scaling.md).
- [x] Verify [paired API startup](../tests/ForumReports.Tests/ReplicaStartupTests.cs) before and after migration. Check [concurrent seeding and reconciliation](../tests/ForumReports.BrokerTests/BrokerTests.cs) on shared databases, including a populated Reports upgrade.
- [x] [Scale each API 1 → 2 → 1 in CI](../CONTRIBUTING.md#multi-process-scaling) with PostgreSQL, RabbitMQ and production Wolverine coordination. Verify counts, one threshold crossing, one block and projection convergence after replay.
- [x] Verify concurrent assessments and recovery after losing a worker. Keep the combined host until measurements justify a split.

## 2. Observability and reliability

- [x] Extend [OpenTelemetry](operations.md#observe-delivery-and-latency) and structured logs to cover backlog age, outbox delivery, retries and inference.
- [x] Fix the [offline workload and targets](../tests/load/README.md) for latency, throughput, errors, recovery and cost.
- [x] Test [producer and consumer crashes](../tests/ForumReports.BrokerTests/CrashTests.cs), worker lease recovery, stale-owner rejection and poison message isolation. Verify committed work survives.

## 3. Google Cloud deployment

- [x] Prepare [independent releases](../terraform/README.md#deploy) and post-deployment checks. Rehearse digest promotion and binary rollback locally.
- [x] Compare fixed one- and two-replica [burst runs](../tests/load/README.md). Exercise local broker interruption and restore all four service databases into disposable copies.
- [ ] Verify image parity, IAP, rollout, reboot and rollback on private staging. Repeat [recovery drills](operations.md#staging-recovery) with the persistent disk and broker.
- [x] Measure [step-up capacity](../tests/load/README.md#step-up-capacity) on one staging VM: about 30 reports/s offline, CPU-bound.
- [x] Bound connections for replicas: EF through PgBouncer, Wolverine storage direct ([ADR 0008](decisions/0008-connection-pooling.md)).
- [x] Stop the Moderation claim from leasing several jobs and stranding them until the lease expires.
- [x] Move staging PostgreSQL, PgBouncer and RabbitMQ to a separate, disposable data VM ([ADR 0010](decisions/0010-staging-data-host.md)).
- [x] Measure step-up capacity with the separate data VM ([results](../tests/load/README.md#private-staging-separate-data-vm)).
- [x] Move staging RabbitMQ to its own broker VM ([ADR 0010](decisions/0010-staging-data-host.md#why-rabbitmq-has-its-own-vm)).
- [x] Measure step-up capacity with the broker VM: 100 reports/s pass, 130 fail ([results](../tests/load/README.md#private-staging-separate-broker-vm)).
- [x] Define an autoscaled service VM group, an internal load balancer and a load driver VM ([ADR 0011](decisions/0011-staging-autoscaling.md)).
- [x] Measure fixed groups of one, two and three service VMs, then observe scale-out and scale-in under sustained load: the data VM limits all three near 100 reports/s ([results](../tests/load/README.md#private-staging-autoscaled-service-vms)).
- [x] Batch submissions, verdicts and blocks. Locally, ten logical CPUs sustain 2000 reports/s for ten minutes inside the gates ([results](../tests/load/README.md#local-scale-stack)).
- [x] Deploy the batching to staging, enlarge the data VM and tune batches: 12 vCPUs sustain 2300 reports/s for ten minutes inside the gates ([results](../tests/load/README.md#private-staging-batching-and-a-larger-data-vm)).
- [ ] Observe scale-out from one to two service VMs at these rates.
- [ ] Exercise sustained load, hot authors, bursts and slow inference during rolling upgrades, zone loss and database failover on a multi-zone topology.
- [ ] Publish capacity, cost and first bottleneck per replica count before autoscaling. Rehearse traffic limits and return to known-safe fixed capacity.

## 4. ML development

- [ ] Version a labeled dataset, freeze the held-out split and automate the [evaluation protocol](ai-roadmap.md#next-experiments). Compare TF-IDF and logistic regression for R3 with the [offline baseline](ai-roadmap.md).
- [ ] Compare semantic classifiers, LLMs and hybrid routing on identical inputs. Report precision, recall, latency and cost. Evaluate ONNX only for a promising exportable model.
- [ ] Run shadow predictions without enforcement under predefined error and spending limits.

## 5. Production readiness

- [ ] Require authenticated identity, role checks, TLS and per-caller rate limits before accepting real traffic.
- [ ] Define retention and audit requirements. Test human review, appeals and corrections across cached verdicts, counters and blocks before promoting a model.
