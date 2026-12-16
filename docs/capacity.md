# Capacity

**Private staging sustains 2300 reports per second for ten minutes on 12 vCPUs**, with no errors, exact counts and every latency target met. The same quota held less than 200 before the changes described here.

Every figure uses the offline rules. A remote model would become the limit long before the database does.

## Targets

| Measure | Target |
| --- | --- |
| Submission latency | p95 ≤ 250 ms, p99 ≤ 500 ms |
| Report to visible verdict | p99 ≤ 2 s |
| Report to visible block | p99 ≤ 3 s |
| HTTP errors, lost reports, wrong counters, missed blocks | 0 |

Each author receives five reports on one post, so every fifth report ends in a block. Latency counts from the scheduled send time, and a slow system cannot lower the load. After a run the [driver](../tests/load/README.md) checks every author's counter and block.

## Result

Two `t2d-standard-2` service VMs, a `t2d-standard-4` data VM, an `e2-standard-2` broker VM and an `e2-standard-2` load driver. Latencies are in milliseconds.

| Reports/s | Duration | HTTP p95 / p99 | Verdict p99 | Block p99 | Data / service CPU | Result |
| ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2100 | 60 s | 44 / 178 | 797 | 1,280 | 79 / 86% | pass |
| **2300** | **10 min** | **39 / 55** | **842** | **1,204** | **85 / 88%** | **pass** |
| 2400 | 10 min | 41 / 98 | 1,460 | 1,871 | 86 / 90% | pass, at the edge |
| 2500 | 60 s | 134 / 1,243 | 4,681 | 5,128 | 87 / 90% | fail |
| 2900 | 60 s | 94 / 220 | 14,300 | 14,956 | 88 / 94% | fail |

The run at 2300 accepted 1,380,000 reports. Afterwards all services agreed on every count and no message was left unfinished. Two of its 60 ten-second windows had an HTTP p95 above 250 ms, at worst 292 ms. At 2400 the last window reached 916 ms, so plan on 2300.

Above the limit the system falls behind instead of failing: at 2900 it still accepted every report without an error, but verdicts arrived up to 14 seconds late.

## How it got there

| Step | Passed | Failed | Run | What limited it |
| --- | ---: | ---: | ---: | --- |
| One `e2-medium` VM runs everything | 30 | 40 | 30 s | CPU |
| PostgreSQL and RabbitMQ on an `e2-standard-2` data VM | 60 | 80 | 30 s | Data VM CPU |
| RabbitMQ on its own VM | 100 | 130 | 30 s | Service and data VM CPU |
| One to three service VMs behind a load balancer | 100 | 130 | 30 s | Data VM CPU, at every group size |
| Messages carry up to 100 items, with shared transactions | 200 | 250 | 60 s | Data VM CPU |
| Four-core data VM, 4 GB of shared buffers, two PgBouncer processes | 500 | 700 | 60 s | Service VM CPU |
| Batches wait 150 ms instead of 20, eight assessment loops | 1200 | 1500 | 60 s | Service VM CPU |
| Service VMs with whole physical cores | 2100 | 2500 | 60 s | Service and data VM CPU |

The first four steps used an earlier script with the same HTTP p95 and verdict targets, without block checks. In the last step the driver also sampled fewer authors, which removed some polling load; its share of the gain was not measured.

**Short runs overstate capacity.** The batched version passed 200 reports/s for one minute and failed the same rate over ten minutes with a verdict p99 of 13.5 s.

### Why batches mattered most

At 250 reports/s PostgreSQL committed about 3,350 transactions per second, or 13 per report, against 110 when idle. The load was spread over three VMs and batches closed after 20 ms, so most held one or two messages. Longer waits fill them. At 2100 reports/s, with the two statement changes below, a report costs about 2.6 commits.

The price is latency at low rates: the median verdict takes 0.3–0.4 s instead of 0.1–0.2 s.

### Removing statements helped less

Wolverine's connections stopped running `DISCARD ALL` on every reuse ([ADR 0008](decisions/0008-connection-pooling.md#why-the-durability-connection-skips-the-reset)), and Moderation stores a batch of reports with one statement. Commits at 2100 reports/s fell from about 7,200 to 5,400 per second and verdict p99 from 1,251 to 797 ms. Service CPU did not change, so the one-minute limit stayed between 2100 and 2500.

## Local runs

The [local scale stack](../tests/load/scale.yml) confines every container to ten logical CPUs of an i7-14650HX. It sustained 2000 reports/s for ten minutes (HTTP p95 87 ms, verdict p99 696 ms, block p99 1,274 ms, 5.7 cores) and passed 3500 for one minute. A run at 4000 passed once and failed on a fresh stack; 4500 failed twice.

### Killed instances

Each instance was killed for ten seconds during one minute at 2000 reports/s. Afterwards Reports and Moderation held the same reports, all queues were empty and no counter was wrong. Latencies are in milliseconds.

| Killed | HTTP errors | Verdict p99 | Block p99 |
| --- | ---: | ---: | ---: |
| Moderation, one of two | 0 | 1,769 | 2,933 |
| Reports, one of two | 12,393 of 120,000 | 60,059 | 60,059 |
| Accounts, the only one | 0 | 415 | 15,608 |

The local driver has no health checks and kept sending half of its requests to the killed Reports instance. Its late verdicts include authors whose reports were never accepted.

## Not measured

- Autoscaling from one to two service VMs at these rates. All runs used a fixed group. Earlier, at 100 reports/s, the group grew from one VM to three and shrank again; a new VM was healthy two to three minutes after it was added.
- A remote model, a popular author who receives most reports, rolling upgrades and zone loss under load.
- Runs longer than ten minutes.
- Cost per report.

Service and data VMs run out of CPU at nearly the same rate, so moving vCPUs between them will not help. More capacity needs a larger quota, less work per report or [another design](plan-10k.md).
