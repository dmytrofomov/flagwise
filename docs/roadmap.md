# Roadmap

The [engineering plan](improvement-plan.md) sequences reliability work, operational exercises and deployment checks across the existing four services.

**Next up: authentication.** The APIs trust identity headers, which limits the system to private, synthetic use. Offline ML experiments can proceed in parallel. See [system design](system-design.md) for what runs today.

## Current baseline

[System design](system-design.md) covers service ownership, failure recovery and replica safety. [VM staging](../terraform/README.md) and [local Kubernetes](../deploy/README.md) are available today. The [capacity report](capacity.md) records the offline baseline of 2300 reports per second.

## 1. Production readiness

- [ ] Require authenticated identity, role checks, TLS and per-caller rate limits before accepting real traffic.
- [ ] Define retention and audit requirements. Test human review, appeals and corrections across cached verdicts, counters and blocks before promoting a model.

## 2. Cloud operations

- [ ] Run the chart on GKE across three zones after the steps in [ADR 0012](decisions/0012-kubernetes.md#before-gke), then retire the service VMs.
- [ ] Observe scale-out from one to two service VMs at 2300 reports/s.
- [ ] Verify reboot and rollback on private staging, and repeat the [recovery drills](operations.md#staging-recovery) there.
- [ ] Exercise popular authors, bursts and slow inference during rolling upgrades, zone loss and database failover on a multi-zone topology.
- [ ] Publish cost per report. Rehearse traffic limits.

## 3. ML development

- [ ] Version a labeled dataset, freeze the held-out split and automate the [evaluation protocol](ai-roadmap.md#next-experiments). Compare TF-IDF and logistic regression for R3 with the [offline baseline](ai-roadmap.md).
- [ ] Compare semantic classifiers, LLMs and hybrid routing on identical inputs. Report precision, recall, latency and cost. Evaluate ONNX only for a promising exportable model.
- [ ] Run shadow predictions without enforcement under predefined error and spending limits.

## Under consideration

A [log-based design](plan-10k.md) for 10,000 reports per second. Nothing in it is built.
