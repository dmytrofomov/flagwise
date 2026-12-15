# ADR 0011 · Autoscaled service VMs on staging

**Accepted.** Private staging runs the four APIs on a managed group of identical VMs behind an internal load balancer. Google Compute Engine adds or removes VMs to hold average CPU near 60%, from one VM to three. Scaling works in both directions, but the data VM limits capacity: one, two and three VMs all pass 100 reports per second and fail at 130 ([results](../../tests/load/README.md#private-staging-autoscaled-service-vms)).

## Context

With PostgreSQL and RabbitMQ on their own hosts ([ADR 0010](0010-staging-data-host.md)), one service VM passed [100 reports per second](../../tests/load/README.md#private-staging-separate-broker-vm) and failed at 130. The service VM was the busiest host. It also ran the load driver, so that run could not separate the two.

[ADR 0007](0007-horizontal-scaling.md) asks to evaluate managed VM groups before Kubernetes and to keep one combined host until measurements justify a split.

## Decision

| Concern | Decision |
| --- | --- |
| Unit of scale | One VM with all four APIs, from an immutable instance template. Default `e2-standard-2` |
| Group | Zonal managed instance group `<prefix>-api`. The data host has one zone, so spreading the APIs would not survive its loss |
| Signal | Average CPU, target 60%. A new VM is ignored for four minutes while it installs Docker and starts. At most one VM is removed per ten minutes |
| Limits | One to three VMs, enforced by the connection budget below |
| Traffic | Internal passthrough load balancer at `10.10.0.20`, ports 5101–5104. Each API has its own backend and `/health/ready` check |
| Repair | The group recreates a VM when Reports fails `/health/live`. Readiness is not used: a new VM cannot repair a database or broker outage |
| Release | A new template replaces VMs one at a time: one extra VM first, none unavailable. The workflow verifies images and readiness on every VM |
| Migrations | Each VM runs the migration jobs before its APIs, as before. Three concurrent jobs per service succeeded on empty and on migrated databases, five rounds each |
| Load driver | VM `<prefix>-driver`, the only host besides IAP and Google's health checkers that reaches the APIs. Stop it between tests |

### Connection budget

Each service VM can open 44 direct PostgreSQL connections: four durability pools of ten and four advisory locks. PgBouncer opens up to 40 for all VMs. Three VMs, one more during a rollout and 30 in reserve need 246, so staging PostgreSQL now allows 250. A [Terraform test](../../terraform/app/release.tftest.hcl) checks this sum.

### Why not a shared-core machine

`e2-medium` sustains one of its two vCPUs. If usage is reported against both, a throttled VM could stay under the 60% target and never trigger scaling. This was not measured; a standard type avoids the question.

## Consequences

- CPU does not show a moderation backlog caused by slow inference. Staging uses the offline assessor, so CPU follows the load. Add a signal for due jobs before enabling a remote model.
- A new VM takes minutes to serve because it installs Docker and pulls images. The autoscaler answers sustained load, not short bursts. A prebuilt VM image would shorten this.
- More service VMs lower latency and add redundancy, but not throughput. The data VM ran at 82–95% CPU during 15 minutes at 100 reports per second, and verdict p99 reached 25 seconds. Reduce database work per report or enlarge the data VM before raising the group limit.
- New APIs answer slowly until they warm up, and the load balancer sends them traffic as soon as they are ready.
- The load balancer assigns connections, not requests. A client that keeps its connections open does not reach new VMs until it reconnects.
- The staging project's quota is 12 vCPUs across all regions. Three service VMs with the data, broker and driver VMs use all 12, which leaves no room for the extra rollout VM. Stop the load driver before a release, or raise the quota.
- A release replaces every service VM, even when one API changed.
- VM names change on each replacement. Find them with `terraform output list_service_vms_command`.
