# ADR 0010 · Separate, disposable data host on staging

**Accepted.** Private staging runs PostgreSQL, PgBouncer and RabbitMQ on their own small VM. The service VM keeps only the four APIs. Staging data is disposable: it lives on the data VM's boot disk and has no snapshots. A script empties every service database and broker queue on demand; nothing runs it on a schedule.

## Context

Until December 2026 one `e2-medium` VM ran all seven containers with a persistent data disk and daily snapshots. The [step-up load test](../../tests/load/README.md#step-up-capacity) reached about 30 reports per second before its two shared vCPUs saturated. PostgreSQL and RabbitMQ used roughly half of that CPU.

[ADR 0007](0007-horizontal-scaling.md) adds API replicas before autoscaling. Replicas cannot share a host with the only copy of the data: an autoscaler creates and deletes hosts. Staging holds only synthetic users and reports from demos and load tests, so keeping them has no value.

## Decision

| Concern | Decision |
| --- | --- |
| Data host | VM `<prefix>-db`, default `e2-standard-2`, 20 GB boot disk, static internal address in the staging subnet |
| Containers on it | PostgreSQL, PgBouncer and RabbitMQ, the same images and settings as before |
| Reachability | PostgreSQL `5432`, PgBouncer `6432` and RabbitMQ `5672` from the service VM's network tag only. SSH through IAP. No other ingress |
| Service VM | The four APIs and their migration jobs. Connection strings name the data host's internal address. The [ADR 0008](0008-connection-pooling.md) split is unchanged: EF through PgBouncer, Wolverine storage and migrations direct |
| Durability | None. Data is on the boot disk. Replacing the VM starts empty databases; migrations recreate the schema on the next deploy |
| Reset | [`reset-data.sh`](../../docker/reset-data/reset-data.sh) is installed on the data VM and run by hand (`terraform output data_reset_command`). There is no schedule |
| Old data disk | Removed from Terraform state without deletion. The disk and its snapshots stay in the project until deleted by hand |

The reset purges every broker queue, then truncates every table in each service database except `__EFMigrationsHistory` and Wolverine's node, assignment and control tables. Services keep running and keep their leadership, so nothing restarts. Messages that were in flight during the reset are lost, which is acceptable for synthetic data.

### Why a full reset and not a retention window or a schedule

Records refer to each other across services. A user created three days ago can have posts and reports from yesterday. Deleting by age in one database leaves projections in the others that refer to users or posts that no longer exist, so blocking and report counts would misbehave. A full reset keeps every database consistent with the others. A retention window needs per-service deletion order and a rule for orphaned projections, which staging does not justify. A scheduled reset was rejected as well: it would wipe data during a long load test or a demo, and the data VM's 20 GB disk outlasts synthetic runs. Replacing the VM or running the script is enough.

## Consequences

- The data VM is a single point of failure for staging. Production needs managed or replicated storage.
- `max_connections` on the data VM still bounds the number of API replicas ([budget](0008-connection-pooling.md#rules)).
- Recovery drills that relied on the persistent disk and snapshots no longer apply to staging. [Restore drills](../operations.md) run against local Compose.
- Cost: an `e2-standard-2` costs about USD 50 a month in `europe-central2`. The first deployment used a shared-core `e2-small` (about USD 13). It passed 30 reports per second but its load average reached 16 at 40, with RabbitMQ the largest consumer, while the service VM stayed below 1.3. Shared-core machines throttle under sustained load, so the default is a standard type.
