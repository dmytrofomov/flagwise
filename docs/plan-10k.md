# Plan: 10,000 reports per second on 12 vCPUs

**Proposal.** Nothing described here is built. Figures not marked as measured are estimates that a prototype must confirm.

## Goal

- 10,000 submitted reports per second for at least ten minutes on 12 vCPUs, not counting the load driver.
- The same [targets](capacity.md#targets) as today, with zero errors and exact counters.
- Losing one of three machines loses no report that a client saw accepted with `201`.

Out of scope: authentication, appeals and multiple regions.

## Why not the current architecture

Measured locally on 10 logical CPUs with the offline rules ([results](capacity.md#local-runs)):

| Reports/s | Duration | Cores | CPU per report | Cores for 10,000/s at that cost |
| ---: | ---: | ---: | ---: | ---: |
| 2000 | 10 min | 5.7 | 2.9 ms | 29 |
| 3500 | 60 s | 7.7 | 2.2 ms | 22 |

Reports get cheaper under load because batches grow. Much of the cost remains: several PostgreSQL transactions per report, inbox and outbox tables, and transfers between services. The goal needs about 0.6 ms.

Before writing a new system, test a cheaper option: **merge Reports and Moderation into one service** on the current stack. The transfer between them disappears and PostgreSQL's guarantees stay. The estimate is 1–1.3 ms per report, roughly 7,000–9,000 reports per second with no headroom. If that covers the real need, the log is unnecessary.

## Budget

| Part | Cores | CPU ms per report |
| --- | ---: | ---: |
| HTTP, duplicates, counters | 2.0 | 0.20 |
| Redpanda, three copies | 1.5 | 0.15 |
| Moderation by rules | 0.5 | 0.05 |
| PostgreSQL, writes for reading | 1.5 | 0.15 |
| Network, OS, telemetry | 0.5 | 0.05 |
| **Total** | **6.0 of 12** | **0.60** |

Half is free on purpose. If one of three machines fails, the other 8 cores run at about 75%.

## Architecture

Three identical machines with 4 vCPUs each. PostgreSQL runs on one of them.

```mermaid
flowchart LR
    C[Client] --> LB[Load balancer] --> H[Any machine]
    H --> L[(Redpanda<br/>48 partitions × 3 copies)]
    L --> O[Partition owner<br/>duplicates, counters, verdicts, rules]
    O -->|decision| H
    O --> B[(blocks)] --> M[Memory of every machine]
    O -->|unclear posts| A[LLM] -->|verdict| L
    L --> S[Hot standby<br/>same state]
    L --> W[Batch writer] --> P[(PostgreSQL<br/>search and support)]
```

The post ID contains the partition, so any machine can route a report.

### Technologies

| Choice | Purpose | Fallback |
| --- | --- | --- |
| Redpanda | The log and source of truth, one core per machine | Apache Kafka: the same protocol |
| .NET 11 | The existing code is C# | Rust, if stage 0 misses the budget |
| Memory and snapshots | The partition owner's state | RocksDB when the state does not fit in memory |
| PostgreSQL | Reading only | None |

Redpanda's license (BSL) restricts offering it as a hosted service. Check it for the intended use first.

### Topics

| Topic | Key | Content | Retention |
| --- | --- | --- | --- |
| `author-events` | Author ID | Posts, reports, LLM verdicts, rules version changes | Until the snapshot, then archive |
| `llm-requests` | Author ID | Unclear posts | By time |
| `blocks` | Author ID | Blocked authors | Latest value |

Everything about one author is in one partition, so a post always precedes its reports. There is no separate state topic: the state can always be computed from `author-events`.

## The path of a report

1. The receiving machine checks its copy of `blocks`. A blocked reporter gets `403`. Otherwise it reads the author's partition from the post ID and appends the report to the log.
2. The log stores the report on at least two of three machines.
3. The partition owner reads it **back from the log**. The first record of a reporter and author pair becomes the report, later ones are duplicates. The owner also checks that the post exists.
4. The owner sends the decision to the receiving machine, and the client gets `201`, `404` or `409`.
5. A known verdict for the post applies at once. Otherwise the owner applies the rules. Only an unclear post goes to the LLM, once per post and not per report.
6. At the threshold the owner writes the block to `blocks`.
7. A separate process copies changes to PostgreSQL in batches.

## Approach

1. **The log decides.** Record order is the same for everyone, so even two machines that both believe they own a partition reach the same result. Log transactions and fencing are unnecessary. The price is a few milliseconds for reading back.
2. **Processing is deterministic.** The same log always gives the same state. Time comes from the event, and a new rules version starts with a record in the log; otherwise the owner and the standby could differ. For the same reason the reporter's block is checked before the write: `blocks` is another topic, and order between topics is not guaranteed.
3. **Hot standby.** A second machine reads the same partition and keeps the state ready. Stage 3 measures its cost in CPU and memory.
4. **Repeats are safe.** Blocks and LLM requests have stable IDs. A new owner sends everything unanswered again.
5. **Repeated writes of one request.** If a network retry puts a report in the log twice, both records carry the same ID and the second is not a duplicate report.
6. **Snapshots leave the machine.** Old events are deleted only after a snapshot is stored elsewhere.
7. **Admission control.** Under overload the system answers `429` instead of growing a queue.
8. **Grouping without a timer.** While one group is written the next one collects, as [submissions](../src/Services/Reports/Reports.Api/Features/SubmitReport/GroupedWork.cs) do today.

### Keeping .NET cheap

- Binary events. JSON only at the HTTP edge, through source generation.
- State in arrays of structs instead of millions of objects, to spare the garbage collector.
- The partition number inside the ID of a new post. Existing posts need a lookup table.

### A rule that would change

Today the [database guarantees](../AGENTS.md#rules) duplicate prevention and the threshold. Here the order of the log and deterministic processing would. This needs its own decision record before stage 1.

## Stages

Each stage starts only after the previous one meets its condition.

| Stage | Work | Condition |
| --- | --- | --- |
| **0a. Log prototype** | HTTP → log → read back → duplicates and counter | 10,000/s for 10 min, HTTP within targets, at most 0.35 ms CPU per report including Redpanda |
| **0b. Merged service** | Reports and Moderation together on the current stack | Cost per report and ceiling measured |
| **Choice** | Compare 0a and 0b with the real need | Decision recorded |
| 1. Full path | Moderation by rules, and blocks | Verdict p99 ≤ 2 s, block p99 ≤ 3 s |
| 2. Reading | Batched writes to PostgreSQL | At most 5 s behind, at most 0.6 ms CPU per report in total |
| 3. Failures | Hot standby; kill a machine, the broker, a partition owner, PostgreSQL | No lost reports, recovery within 30 s |
| 4. Transition | The new system beside the old one, counters compared | Full match |
| 5. Google Cloud | The same test on three VMs | The same targets |

Both prototypes live apart and leave the current services unchanged. If 0a fails, stop there without having rewritten the system.

### Transition (stage 4)

1. Copy posts, pairs, counters and blocks from PostgreSQL to the log.
2. Send a copy of live reports to the new system without affecting users.
3. Compare counters and blocks until they match completely.
4. Switch intake. Keep the old system ready to return, and copy changes made after the switch back to it.

## Risks

- **LLM.** With five reports per post, 10,000 reports per second mean 2,000 new posts per second. Sending all of them to an LLM is unrealistically expensive. Rules must settle nearly all posts. LLM verdicts will not fit in 2 s and need their own target.
- **Data volume.** A constant 10,000/s is 864 million reports a day, roughly 250 GB of log per copy. Peaks are no problem. A constant stream needs short retention, an archive and less data in PostgreSQL.
- **One extremely popular author** is limited to one thread, because a partition cannot be split.
- **Uneven partitions.** A few busy authors on one machine can overload it before the others.
- **Memory.** Reporter and author pairs grow with the forum and are stored twice, by the owner and the standby. Estimate their size before stage 1.
- **Quota.** The Google Cloud project has 12 vCPUs in total. The load driver needs a larger quota or another project.
- **Core speed.** Cloud vCPUs may be slower than local cores. Only stage 5 gives the final result.

## Open questions

1. Is 10,000/s a short peak or a constant stream? Retention and disks depend on it.
2. What share of posts should reach the LLM, and how long may such a verdict take?
3. May the support view lag by up to 5 seconds?

Stage 0 does not need the answers.
