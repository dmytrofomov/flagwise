# Offline reliability baseline

Run from the repository root with Python 3.11+ and Docker Compose supporting `!override`. Use a fresh project volume for each run. The last command removes only this benchmark stack and its data.

```sh
docker compose -p flagwise-baseline -f docker-compose.yml -f tests/load/compose.yml up --build -d
python tests/load/baseline.py
docker compose -p flagwise-baseline -f docker-compose.yml -f tests/load/compose.yml down -v
```

For two replicas per API, set `REPLICAS=2` in the environment of **both** Compose and Python before running the commands. The client alternates requests between loopback ports for each API. Use `python tests/load/baseline.py --burst` for batches of 25 concurrent submissions every five seconds, five per author. Both modes have the same total volume.

[Compose limits](compose.yml) give each API replica 1 CPU and 768 MiB. PostgreSQL gets 2 CPUs and 2 GiB, RabbitMQ 1 CPU and 1 GiB. Keep the host otherwise idle. Record the commit, image digests, host capacity and Python version with results. OTLP is disabled. Moderation uses `offline-structural-v1` with two worker loops.

Seed 4242 shuffles five reporters for each fresh author. In steady mode, each second they submit five reports 200 ms apart against one repeated-link post, exercising both assessment and cache reuse. Discard 10 seconds of warm-up and drain before measuring 60 seconds. Expect 300 valid reports and 60 blocked authors. The driver uses 32 threads and polls every 100 ms. Nearest-rank latencies start at scheduled submission, including driver delay. Block lag starts at the fifth submission.

| Gate | Engineering target |
| --- | --- |
| Successful submissions per second | ≥ 4.9 including final HTTP overrun |
| Submission latency | p95 ≤ 250 ms, p99 ≤ 500 ms |
| Visible verdict and block | p99 ≤ 2 s and ≤ 3 s respectively |
| Unexpected HTTP errors, timeouts, missing or extra results | 0 |
| Single process crash with storage intact | Recover within 120 s of termination, zero committed records lost |
| Staging budget | ≤ USD 0.10 per 1,000 successful reports |

The script exits nonzero on workload failure. Run the [broker and scale tests](../../CONTRIBUTING.md#multi-process-scaling) separately for recovery. They cover unconfirmed delivery, broker redelivery, a killed lease holder and poison isolation. [Worker tests](../ForumReports.Tests/AssessmentJobTests.cs) reject stale completions.

Cost is a staging target. Divide the measured window's allocated compute, storage, broker, network, telemetry and inference charges by successful reports and multiply by 1,000. Include idle capacity during the window. Local timings cannot establish cloud costs or model latency.



## Local observations

One run per row with API code from `e7c94c5`, Python 3.14.3 and Docker Desktop (24 CPUs, 31.2 GiB available to Docker). Each completed 300 submissions and 60 blocks without errors. Times are milliseconds.

| Pattern | Replicas per API | HTTP p95 | HTTP p99 | Verdict p99 | Block p99 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Steady | 2 | 42 | 44 | 390 | 210 |
| Burst | 1 | 70 | 74 | 494 | 584 |
| Burst | 2 | 87 | 91 | 500 | 512 |

All runs met the latency gates at 5 reports/s. They do not establish peak throughput or a scaling advantage. Repeat at increasing rates on staging to identify the first saturated resource.

## Local scale stack

Uncommitted code on top of `7585f42`, i7-14650HX, Docker Desktop. [scale.yml](scale.yml) confines every container to logical CPUs 0-9 and [flood.cs](flood.cs) ran on two others. Two Reports, two Moderation, one Accounts and one Posts instance. Moderation used the offline rules, with five reports per author and post. The gates are the ones above. The driver checks the verdict and block latency of a sample, then every author's counter and block.

| Reports/s | Duration | HTTP p95 / p99 | Verdict p99 | Block p99 | Cores | Result |
| ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2000 | 10 min | 87 / 233 | 696 | 1,274 | 5.7 | pass |
| 2500 | 60 s | 67 / 83 | 456 | 925 | 7.0 | pass |
| 3000 | 60 s | 70 / 86 | 438 | 991 | 7.2 | pass |
| 3500 | 60 s | 77 / 96 | 500 | 1,053 | 7.7 | pass |
| 4000 | 60 s | | | | | passed once, failed on a fresh stack |
| 4500 | 60 s | | | | | fail, twice |

Latencies are in milliseconds. There were no errors and every counter and block was exact. The one-minute ceiling is between 3500 and 4000 reports/s. Only 2000 reports/s is confirmed beyond one minute. In that run 5 of 60 ten-second windows had an HTTP p95 above 250 ms, at worst 479 ms. The cause of these pauses is not known.

**What made the difference.** Thirty-second overloads at 1600 reports/s, before messages carried more than one item:

| RabbitMQ prefetch | Parallel batches | Reports/s completed | Verdict p99 |
| ---: | ---: | ---: | ---: |
| 20 | 8 | 780 | 31.4 s |
| 500 | 8 | 821 | not recorded |
| 500 | 24 | 1,436 | 3.0 s |
| 500 | 64 | 1,438 | not recorded |

Shared verdict messages, grouped submissions and batched blocking then cut CPU per report from about 6.3 ms to 2.9 ms. Before blocking was batched, a ten-minute run at 2000 reports/s met the HTTP and verdict gates but left about 87,000 authors waiting to be blocked. The driver did not check blocks at that time.

**Killed instances.** Each was killed for ten seconds during one minute at 2000 reports/s. Afterwards Reports and Moderation held the same reports, all queues were empty and no counter was wrong.

| Killed | HTTP errors | HTTP p99 | Verdict p99 | Block p99 |
| --- | ---: | ---: | ---: | ---: |
| Moderation, one of two | 0 | 83 | 1,769 | 2,933 |
| Reports, one of two | 12,393 of 120,000 | 7,216 | 60,059 | 60,059 |
| Accounts, the only one | 0 | 85 | 415 | 15,608 |

The driver has no health checks and kept sending half of its requests to the killed Reports instance. Its late verdicts include authors whose reports were never accepted. A killed Moderation instance delays its leased jobs until the lease expires, up to 60 seconds. Run two Accounts instances if blocks must not wait for a restart.

These are local cores without a load balancer or a real model. [Staging results](#private-staging-batching-and-a-larger-data-vm) are below.

## Step-up capacity

[`stepup.py`](stepup.py) raises the rate in 30-second steps until a gate fails: achieved rate below 95%, any HTTP error, p95 above 250 ms, verdict p99 above 2 s, more than 1% of verdicts later than 30 s, or reports still pending after the drain. The last passing step is the capacity. Names are unique per run, so it can repeat on a populated database. Run it on the host that serves the APIs, or through tunnels on ports 5101–5104. On staging, run it on the load driver VM with `HOST=10.10.0.20`, the load balancer. Use `DURATION=600` or longer to see the autoscaler act.

```sh
STATS="docker" python tests/load/stepup.py
```

Set `STEPS`, `DURATION`, `DRAIN`, `HOST` and `BASE_PORT` to change the schedule. Setup uses eight concurrent requests (`PREP_WORKERS`). The script creates users, posts and reports that stay in the databases.

### Private staging, before connection pooling

One `e2-medium` VM (2 shared vCPUs, 4 GiB) in `europe-central2-a` ran all six containers and the driver, with images from `756099c` and the offline assessor. Times are milliseconds. Load average is the peak for the step.

| Reports/s | HTTP p95 | HTTP p99 | Verdict p99 | Load average | Result |
| ---: | ---: | ---: | ---: | ---: | --- |
| 5 | 26 | 35 | 348 | 2.5 | pass |
| 10 | 32 | 44 | 304 | 2.5 | pass |
| 15 | 53 | 69 | 383 | 4.5 | pass |
| 20 | 108 | 158 | 636 | 3.7 | pass |
| 30 | 135 | 191 | 690 | 7.5 | pass |
| 40 | 279 | 363 | 4,472 | 13.6 | fail: HTTP p95, verdict p99 |

Capacity is about 30 reports/s. CPU saturates first: PostgreSQL, Reports, RabbitMQ and Moderation used the most. Memory stayed below 2.3 GiB. Plan on about 25 reports/s sustained, because shared-core machines can be throttled. A real model makes Moderation the bottleneck sooner, since each replica runs two assessment loops.

Two failures came before CPU. Setup with 128 concurrent requests exhausted PostgreSQL's 100 connections and returned `500` (`53300`); [ADR 0008](../../docs/decisions/0008-connection-pooling.md) addresses this. One run at 20 reports/s also left 10 of 600 verdicts pending beyond 30 s after the Moderation worker logged `InvalidOperationException`; the job waits for its lease before another attempt. The claim query could lease two jobs at once and then fail; it now selects its row in a materialized CTE.

### Private staging, with PgBouncer

Same VM with images from `bddee91` ([ADR 0008](../../docs/decisions/0008-connection-pooling.md)): EF through PgBouncer, Wolverine storage direct. One full run passed 5–20 reports/s and failed at 30.

| Reports/s | HTTP p95 | Verdict p99 | Load average | Result |
| ---: | ---: | ---: | ---: | --- |
| 5 | 160 | 556 | 4.8 | pass |
| 10 | 109 | 586 | 4.5 | pass |
| 15 | 62 | 370 | 4.6 | pass |
| 20 | 90 | 533 | 6.7 | pass |
| 30 | 3,044 | 13,809 | 12.5 | fail: rate, HTTP p95, verdict p99 |

PostgreSQL peaked at 60 client connections, 35 of them EF through PgBouncer. A repeat at 30 reports/s met the HTTP gate (p95 192 ms) with 1 µs average pool wait but failed on verdicts (p99 61.6 s): the claim bug above stranded jobs for a full lease. CPU stayed at 92–96% with no steal, and PgBouncer used up to a third of one core. On this machine pooling bounds connections but does not raise throughput.

With every container limited to 0.3 CPU locally, the old claim failed 24 times at 30 reports/s (verdict p99 60.7 s). The fixed claim had no failures and passed 10–40 reports/s with verdict p99 at most 1.6 s.

### Private staging, separate data VM

Images from `01ad4ff` ([ADR 0010](../../docs/decisions/0010-staging-data-host.md)). The `e2-medium` service VM ran the four APIs and the driver. A shared-core `e2-small` data VM ran PostgreSQL, PgBouncer and RabbitMQ.

| Reports/s | HTTP p95 | Verdict p99 | Service VM load | Result |
| ---: | ---: | ---: | ---: | --- |
| 5 | 49 | 342 | 0.8 | pass |
| 10 | 30 | 329 | 0.9 | pass |
| 15 | 25 | 339 | 0.9 | pass |
| 20 | 101 | 1,350 | 1.3 | pass |
| 30 | 77 | 1,424 | 0.9 | pass |
| 40 | 4,775 | 87,880 | 0.7 | fail: rate, HTTP p95, verdict p99, late verdicts |

There were no HTTP errors and no stuck verdicts. At 40 reports/s the data VM's load average rose from 1.8 to 16.6 on two vCPUs while the service VM stayed idle. RabbitMQ used the most CPU, then PostgreSQL.

The same run with a standard `e2-standard-2` data VM, images from `1642636`:

| Reports/s | HTTP p95 | Verdict p99 | Result |
| ---: | ---: | ---: | --- |
| 5 | 50 | 337 | pass |
| 10 | 32 | 344 | pass |
| 15 | 31 | 337 | pass |
| 20 | 29 | 326 | pass |
| 30 | 39 | 329 | pass |
| 40 | 61 | 506 | pass |
| 50 | 60 | 481 | pass |
| 60 | 88 | 1,221 | pass |
| 80 | 97 | 2,756 | fail: verdict p99 |

There were no errors and no stuck verdicts. The service VM's load average stayed below 4.1 including the driver. A separate trace at 80 reports/s found the data VM with no idle CPU, queries slowed from about 1 ms to 5 ms, and more than 100 ready moderation jobs waiting. PgBouncer waits averaged 1.4 ms and broker queues did not grow. RabbitMQ then moved to its own VM ([ADR 0010](../../docs/decisions/0010-staging-data-host.md#why-rabbitmq-has-its-own-vm)).

### Private staging, separate broker VM

Images from `2be2068`. The `e2-medium` service VM ran the four APIs and the driver, an `e2-standard-2` data VM ran PostgreSQL and PgBouncer, and an `e2-standard-2` broker VM ran RabbitMQ.

| Reports/s | HTTP p95 | Verdict p99 | Service VM load | Result |
| ---: | ---: | ---: | ---: | --- |
| 5 | 51 | 359 | 1.4 | pass |
| 10 | 28 | 324 | 1.2 | pass |
| 15 | 22 | 321 | 1.0 | pass |
| 20 | 25 | 322 | 0.9 | pass |
| 30 | 27 | 329 | 1.0 | pass |
| 40 | 29 | 351 | 1.8 | pass |
| 50 | 33 | 357 | 2.3 | pass |
| 60 | 50 | 629 | 3.7 | pass |
| 80 | 49 | 385 | 3.8 | pass |
| 100 | 67 | 518 | 5.0 | pass |
| 130 | 776 | 12,177 | 5.8 | fail: HTTP p95, verdict p99 |

There were no errors and no stuck verdicts. Through 130 reports/s the data VM's load average peaked at 4.3 and the broker VM's at 2.1, both on two vCPUs. The service VM, which also runs the driver, reached 5.8 on its two shared vCPUs, with Reports at 77% and Moderation at 55% of one core. Both the service VM and the data VM are near their limits at 130.
Local image IDs (short) were `777712999ebf` (Accounts), `c8a982a5b279` (Posts), `bbdb9ec0e707` (Reports), `f48cbe5f5e22` (Moderation), `06cad38a5d9f` (PostgreSQL) and `d74949457982` (RabbitMQ).

### Private staging, autoscaled service VMs

Images from `10cc91f` ([ADR 0011](../../docs/decisions/0011-staging-autoscaling.md)). Service, data, broker and driver VMs were each `e2-standard-2`. The driver sent requests through the load balancer. Each group size was fixed, and a discarded warm-up at 10, 20, 40 and 60 reports/s preceded each run. Latencies are in milliseconds.

| Service VMs | 60/s HTTP p95 / verdict p99 | 80/s | 100/s | 130/s | Data VM peak load |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 36 / 374 | 43 / 472 | 70 / 856 | 81 / **9,014** | 4.2 |
| 2 | 41 / 347 | 60 / 474 | 80 / 620 | 244 / **6,902** | 11.0 |
| 3 | 31 / 332 | 100 / 1,303 | 46 / 358 | 123 / **2,107** | 12.2 |

Every size passed 100 and failed only the verdict gate at 130. There were no errors and no stuck verdicts. More service VMs shortened the verdict delay but did not raise capacity.

Without the warm-up, every size failed its first step at 60 reports/s with low CPU. Freshly started APIs are slow at first.

**Sustained load.** 100 reports/s for 15 minutes with the autoscaler at one to three VMs: no errors, HTTP p95 78 ms, verdict p50 184 ms, but verdict p99 25 s, which fails the gate. The 30-second steps therefore overstate sustained capacity. The data VM stayed at 82–95% CPU from the third minute, the broker at about 43% and the driver at 11–16%. When the late verdicts occurred was not recorded.

**Scaling.** The group went from one VM to two while the driver was still creating users and posts, and to three five minutes later. A new VM was healthy two to three minutes after it was added. With three VMs, their average CPU settled at 46%. After the load ended the group dropped to two VMs after 10 minutes and to one after 20.

### Private staging, batching and a larger data VM

Images from `ef905bb`, offline assessor, requests through the load balancer from [flood.cs](flood.cs) on the driver VM. Each row adds one change to the one above and lists one-minute runs. The group size was fixed, and a discarded warm-up at 30, 60 and 100 reports/s came first. All VMs together use 12 vCPUs in every row.

| Configuration | Highest pass | First fail | Busiest VMs at the fail |
| --- | ---: | ---: | --- |
| Three service VMs and the data VM, all `e2-standard-2` | 200 | 250 | data 100% |
| Data VM `t2d-standard-4`, 4 GB `shared_buffers`, 4 GB `max_wal_size`, two PgBouncer processes; two service VMs | 500 | 700 | service 100% |
| Message batches wait 150 ms instead of 20, eight assessment loops instead of two | 1200 | 1500 | service 100% |
| Service VMs `t2d-standard-2` | 2100 | 2500 | service 92%, data 89% |

The last row also samples every 50th author instead of every 20th, as the local runs do, which removes some polling load. Its share of the gain was not measured.

Runs with the last configuration. Latencies are in milliseconds.

| Reports/s | Duration | HTTP p95 / p99 | Verdict p99 | Block p99 | Data / service CPU | Result |
| ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 1200 | 60 s | 29 / 92 | 643 | 965 | 66 / 73% | pass |
| 1500 | 60 s | 33 / 108 | 600 | 1,015 | 72 / 77% | pass |
| 1800 | 60 s | 35 / 95 | 786 | 1,153 | 79 / 83% | pass |
| 2100 | 60 s | 43 / 306 | 1,251 | 1,678 | 84 / 86% | pass |
| 2500 | 60 s | 45 / 69 | 2,864 | 3,276 | 89 / 91% | fail: verdict, block |
| 3000 | 60 s | 114 / 291 | 17,511 | 18,579 | 90 / 95% | fail: verdict, block |
| **2000** | **10 min** | **37 / 51** | **715** | **1,114** | **82 / 84%** | **pass** |

There were no errors, and every counter and block was exact, including in the failed runs. The ten-minute run started on empty databases and accepted 1,200,000 reports. Afterwards Reports and Moderation held the same number of reports, Accounts and Posts the same number of blocked authors, and no inbox, outbox or dead-letter table held unfinished messages.

**Why the first configuration was slow.** At 250 reports/s PostgreSQL committed about 3,350 transactions per second, 13 per report, against 110 per second when idle. The load was spread over three VMs and batches closed after 20 ms, so most held one or two messages. A ten-minute run at 200 reports/s failed there with verdict p99 13.5 s, although one minute had passed. With the last configuration 2000 reports/s needs about 3.5 commits per report.

**What limits it now.** Service and data VMs run out of CPU at nearly the same rate, so moving vCPUs between them will not help. More capacity needs a larger quota or less work per report. Longer batches add latency at low rates: the median verdict at 30-100 reports/s takes about 0.3-0.4 s instead of 0.1-0.2 s.

These runs used two fixed service VMs. Autoscaling from one to two VMs under this load was not tested.

**Fewer statements.** Two later changes on uncommitted code on top of `ef905bb`: Wolverine's storage connections no longer run `DISCARD ALL` each time they return to the pool ([ADR 0008](../../docs/decisions/0008-connection-pooling.md#why-the-durability-connection-skips-the-reset)), and Moderation stores the reports of a batch with one statement. Same VMs and settings.

| Reports/s | Duration | HTTP p95 / p99 | Verdict p99 | Block p99 | Data / service CPU | Result |
| ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 2100 | 60 s | 44 / 178 | 797 | 1,280 | 79 / 86% | pass |
| 2500 | 60 s | 134 / 1,243 | 4,681 | 5,128 | 87 / 90% | fail: HTTP p99, verdict, block |
| 2900 | 60 s | 94 / 220 | 14,300 | 14,956 | 88 / 94% | fail: verdict, block |
| **2300** | **10 min** | **39 / 55** | **842** | **1,204** | **85 / 88%** | **pass** |
| 2400 | 10 min | 41 / 98 | 1,460 | 1,871 | 86 / 90% | pass, at the edge |

At 2100 reports/s PostgreSQL committed about 5,400 transactions per second instead of 7,200, but service CPU did not change, so the one-minute limit stayed between 2100 and 2500. Each ten-minute run started on empty databases, had no errors and ended with matching counts in every service and no unfinished messages.

Plan on 2300 reports/s. Two of its 60 ten-second windows had an HTTP p95 above 250 ms, at worst 292 ms. At 2400 the last window reached 916 ms and the slowest sampled verdict took 3.5 s. The earlier code was not tested for ten minutes above 2000 reports/s, so these runs do not show how much the two changes added.
