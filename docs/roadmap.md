# Roadmap

**Next up — stage 1.** Start by moving migrations and demo seeding out of API startup. The stages below set delivery priorities. Offline ML experiments can begin after stage 1 while infrastructure work continues. See [system design](system-design.md) for what runs today.

## 1. Cloud portability and horizontal scaling

- [ ] Implement the [deployment contract](decisions/0007-horizontal-scaling.md). Run migrations once per release, make demo seeding opt-in and test startup, readiness, liveness and graceful shutdown.
- [ ] Test simultaneous starts on empty and upgraded databases. Concurrent demo seeds must create seven accounts once. Two reconcilers must schedule one retry per eligible record per interval.
- [ ] Run separate processes in CI with real PostgreSQL, RabbitMQ and production Wolverine coordination. Scale each service 1 → 2 → 1 under traffic. Verify exact counts, one logical threshold and block, and converged projections under duplicate and reordered events.
- [ ] Verify worker recovery and concurrency with multiple replicas. Split workers from APIs only if measured demand warrants it.

## 2. Observability and reliability

- [ ] Extend [OpenTelemetry](operations.md#observe-delivery-and-latency) and structured logs to cover backlog age, outbox delivery, retries and inference.
- [ ] Fix the workload, seed, duration, assessor and resource limits. Set targets for throughput, p95/p99 latency, errors, verdict and block lag, recovery time, acceptable data loss and cost per thousand reports.
- [ ] Kill a producer after commit, a consumer before acknowledgement and a worker mid-lease. Verify redelivery, stale-owner rejection, poison message isolation and no lost committed work.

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
