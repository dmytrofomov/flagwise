# Roadmap

**Next up — stage 3.** Prepare private staging and independent service releases. Offline ML experiments can proceed in parallel. See [system design](system-design.md) for what runs today.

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

- [ ] Adapt Terraform and CI/CD for independent service releases. Use the same image digests on Compose and private Google Cloud staging. Automate [post-deployment checks](../terraform/README.md#deploy) and rehearse binary rollback.
- [ ] Test fixed replicas before autoscaling. Exercise sustained load, hot authors, bursts and slow inference during rolling upgrades, zone loss, broker disruption and database failover. Rehearse restore.
- [ ] Publish capacity, cost and the first bottleneck per replica count. If targets fail, return to known-safe fixed capacity and limit admission. Record recovery steps in [operations](operations.md).

## 4. ML development

- [ ] Version a labeled dataset, freeze the held-out split and automate the [evaluation protocol](ai-roadmap.md#next-experiments). Compare TF-IDF and logistic regression for R3 with the [offline baseline](ai-roadmap.md).
- [ ] Compare semantic classifiers, LLMs and hybrid routing on identical inputs. Report precision, recall, latency and cost. Evaluate ONNX only for a promising exportable model.
- [ ] Run shadow predictions without enforcement under predefined error and spending limits.

## 5. Production readiness

- [ ] Require authenticated identity, role checks, TLS and per-caller rate limits before accepting real traffic.
- [ ] Define retention and audit requirements. Test human review, appeals and corrections across cached verdicts, counters and blocks before promoting a model.
