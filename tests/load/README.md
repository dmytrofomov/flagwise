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

Local image IDs (short) were `777712999ebf` (Accounts), `c8a982a5b279` (Posts), `bbdb9ec0e707` (Reports), `f48cbe5f5e22` (Moderation), `06cad38a5d9f` (PostgreSQL) and `d74949457982` (RabbitMQ).
