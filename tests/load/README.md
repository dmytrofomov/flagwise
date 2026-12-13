# Offline reliability baseline

Run from the repository root with Python 3.11+ and Docker Compose supporting `!override`. Use a fresh project volume for each run. The last command removes only this benchmark stack and its data.

```sh
docker compose -p flagwise-baseline -f docker-compose.yml -f tests/load/compose.yml up --build -d
python tests/load/baseline.py
docker compose -p flagwise-baseline -f docker-compose.yml -f tests/load/compose.yml down -v
```

[Compose limits](compose.yml) give each API one replica, 1 CPU and 768 MiB. PostgreSQL gets 2 CPUs and 2 GiB, RabbitMQ 1 CPU and 1 GiB. Keep the host otherwise idle. Record the commit, image digests, host capacity and Python version with results. OTLP is disabled. Moderation uses `offline-structural-v1` with two worker loops.

Seed 4242 shuffles five reporters for each fresh author. Each second they submit five reports 200 ms apart against one repeated-link post, exercising both assessment and cache reuse. Discard 10 seconds of warm-up and drain before measuring 60 seconds. Expect 300 valid reports and 60 blocked authors. The driver uses 32 threads and polls every 100 ms. Nearest-rank latencies start at scheduled submission, including driver delay. Block lag starts at the fifth submission.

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
