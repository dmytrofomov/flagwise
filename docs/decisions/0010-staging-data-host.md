# ADR 0010 · Separate, disposable data and broker hosts on staging

**Accepted.** Private staging runs PostgreSQL and PgBouncer on a data VM and RabbitMQ on a broker VM. The service VM keeps only the four APIs. Staging data is disposable: it lives on the boot disks and has no snapshots. A script empties every broker queue and service database on demand; nothing runs it on a schedule.

## Context

Until December 2026 one `e2-medium` VM ran all seven containers with a persistent data disk and daily snapshots. The [step-up load test](../../tests/load/README.md#step-up-capacity) reached about 30 reports per second before its two shared vCPUs saturated. PostgreSQL and RabbitMQ used roughly half of that CPU.

[ADR 0007](0007-horizontal-scaling.md) adds API replicas before autoscaling. Replicas cannot share a host with the only copy of the data: an autoscaler creates and deletes hosts. Staging holds only synthetic users and reports from demos and load tests, so keeping them has no value.

## Decision

| Concern | Decision |
| --- | --- |
| Data host | VM `<prefix>-db`, default `t2d-standard-4`, 20 GB boot disk, static internal address `10.10.0.10`. PostgreSQL with 4 GB `shared_buffers` and 4 GB `max_wal_size`, and two PgBouncer processes |
| Broker host | VM `<prefix>-mq`, default `e2-standard-2`, 20 GB boot disk, static internal address `10.10.0.11`. RabbitMQ, the same image and settings as before |
| Reachability | PostgreSQL `5432` and PgBouncer `6432` on the data VM, RabbitMQ `5672` on the broker VM, from the service VM's network tag only. SSH through IAP. No other ingress |
| Service VM | The four APIs and their migration jobs. Connection strings name the data and broker hosts' internal addresses. The [ADR 0008](0008-connection-pooling.md) split is unchanged: EF through PgBouncer, Wolverine storage and migrations direct |
| Durability | None. Data is on the boot disks. Replacing the data VM starts empty databases; migrations recreate the schema on the next deploy. Replacing the broker VM loses queued messages; services declare their queues again when they reconnect |
| Reset | [`reset-data.sh`](../../docker/reset-data/reset-data.sh) is installed on both VMs and run by hand (`terraform output data_reset_command`): queues on the broker VM, then databases on the data VM. There is no schedule |
| Old data disk | Removed from Terraform state without deletion. The disk and its snapshots stay in the project until deleted by hand |

The reset purges every broker queue, then truncates every table in each service database except `__EFMigrationsHistory` and Wolverine's node, assignment and control tables. Services keep running and keep their leadership, so nothing restarts. Messages that were in flight during the reset are lost, which is acceptable for synthetic data.

### Why a full reset and not a retention window or a schedule

Records refer to each other across services. A user created three days ago can have posts and reports from yesterday. Deleting by age in one database leaves projections in the others that refer to users or posts that no longer exist, so blocking and report counts would misbehave. A full reset keeps every database consistent with the others. A retention window needs per-service deletion order and a rule for orphaned projections, which staging does not justify. A scheduled reset was rejected as well: it would wipe data during a long load test or a demo, and the data VM's 20 GB disk outlasts synthetic runs. Replacing the VM or running the script is enough.

### Why RabbitMQ has its own VM

With all three on one `e2-standard-2`, staging passed 60 reports per second and missed only the verdict gate at 80. A trace at 80 showed the data VM with no idle CPU and a load average near 10, a third of it kernel time. Every query slowed from about 1 ms to 5 ms, the moderation job queue grew to more than 100 ready jobs, and verdict p99 rose to 20 seconds. PgBouncer was not the limit: the average wait for a server connection was 1.4 ms. Broker queues did not grow. PostgreSQL and RabbitMQ shared the CPU roughly equally at 60 reports per second, so a separate broker host gives PostgreSQL the whole data VM.

### Why the data VM is larger than the others

After submissions, verdicts and blocks were batched, an `e2-standard-2` data VM still reached 100% CPU during ten minutes at 200 reports per second while the three service VMs stayed below 65%. A `t2d-standard-4`, whose vCPUs are whole physical cores, raised the one-minute capacity from 200 to 500 reports per second and moved the limit to the service VMs. The memory settings changed in the same step, so their share is unknown ([results](../../tests/load/README.md#private-staging-batching-and-a-larger-data-vm)).

## Consequences

- The data and broker VMs are each a single point of failure for staging. Production needs managed or replicated storage and a clustered broker.
- `max_connections` on the data VM still bounds the number of API replicas ([budget](0008-connection-pooling.md#rules)).
- Recovery drills that relied on the persistent disk and snapshots no longer apply to staging. [Restore drills](../operations.md) run against local Compose.
- Cost: each `e2-standard-2` costs about USD 50 a month in `europe-central2`. The first deployment used a shared-core `e2-small` for all three containers (about USD 13). It passed 30 reports per second but its load average reached 16 at 40, with RabbitMQ the largest consumer, while the service VM stayed below 1.3. Shared-core machines throttle under sustained load, so no default uses a shared-core type. The `t2d` machines cost more than `e2` ones of the same size; their price was not recorded.
