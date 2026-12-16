# Flagwise

[![CI](https://github.com/dmytrofomov/flagwise/actions/workflows/ci.yml/badge.svg)](https://github.com/dmytrofomov/flagwise/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Flagwise is an event-driven forum moderation system. Users report posts, a moderation service judges each post once, and five distinct valid reporters block its author. No accepted report is lost or counted twice, even when a service crashes halfway.

**It sustains 2300 reports per second for ten minutes on 12 cloud vCPUs**, with no errors and a p99 of 55 ms for submissions and 0.84 s for verdicts. These runs use the built-in rules, not an AI model.

![Capacity grew from 30 to 2100 reports per second in eight steps](docs/images/capacity.svg)

[Capacity](docs/capacity.md) explains each step, what limited it and what was not measured.

## Architecture

```mermaid
flowchart LR
    C([Client]) --> A[Accounts] & P[Posts] & R[Reports]
    A & P & R & M[Moderation] <--> Q{{RabbitMQ}}
    A & P & R & M --> D[(PostgreSQL<br/>one database each)]
    M -.->|optional| L[Language model]
```

Four .NET 11 services share no database and never call each other. Each keeps its own copy of the data it needs, fed by events.

```mermaid
sequenceDiagram
    participant C as Client
    participant R as Reports
    participant M as Moderation
    participant A as Accounts
    participant P as Posts
    C->>R: POST /reports
    R-->>C: 201 pending
    R--)M: AssessmentsRequested
    M--)R: ReportsAssessed
    alt Fifth distinct valid reporter
        R--)A: UserReportThresholdReached
        A--)P: UsersBlocked
        A--)R: UsersBlocked
    end
```

| Problem | Approach |
| --- | --- |
| Saving data and sending its event must not diverge | [Transactional outbox and durable inbox](docs/decisions/0003-ef-core-and-sql.md) with Wolverine |
| Two requests race for the same vote or the threshold | [Unique indexes and atomic counters](docs/system-design.md#where-consistency-matters) in PostgreSQL, not checks in C# |
| A worker dies while judging a post | [Expiring leases](docs/operations.md#inference-and-recovery); a late answer cannot overwrite the winner |
| Events arrive late, twice or damaged | [Retries by kind of failure](docs/decisions/0009-message-failure-policy.md) |
| One transaction per message wastes the database | [Batches](docs/capacity.md#why-batches-mattered-most) of up to 100 messages |
| Every replica opens more connections | [PgBouncer and a connection budget](docs/decisions/0008-connection-pooling.md) checked by a Terraform test |

Tests run against real PostgreSQL and RabbitMQ. They [kill processes](tests/ForumReports.BrokerTests/CrashTests.cs), [scale services up and down](tests/ForumReports.BrokerTests/Scale/ScaleTests.cs) and deliver events twice.

## Run the demo

Use Docker Compose v2 and PowerShell 7. The default setup runs offline without a model key or a local .NET SDK.

```powershell
docker compose up --build -d
pwsh -File ./demo.ps1
```

The [demo](demo.ps1) creates its own users and checks rejection, duplicate prevention and blocking. Stop the stack with `docker compose stop`. For seven optional sample accounts, run `docker compose run --rm --no-deps accounts seed` after startup.

> **Local use only.** The APIs trust identity headers. Anyone with access can impersonate users or support staff. Keep ports private and use synthetic data. [Authentication](docs/roadmap.md#1-production-readiness) is the next step.

## Local API

Send JSON for writes. Use `X-User-Id: <guid>` for posts and reports and `X-Role: Support` for the report summary. Check `GET /health/ready` before sending traffic.

| Service | Port | Routes |
| --- | --- | --- |
| Accounts | 5101 | `POST /users { userName }`, `GET /users`, `GET /users/{id}` |
| Posts | 5102 | `POST /posts { content }`, `GET /posts`, `GET /posts/{id}` |
| Reports | 5103 | `POST /reports { postId, reason }`, `GET /users/{id}/reports` |
| Moderation | 5104 | `GET /rules` |

The offline rules catch repeated links and credentials in URLs. They miss direct threats. [Configure a model](docs/forum-rules.md#optional-model-endpoint) for more, or [reproduce the evaluation](docs/ai-roadmap.md#reproduce-the-baseline).

## Documentation

| To learn | Read |
| --- | --- |
| How the services work together | [System design](docs/system-design.md), [reporting policy](docs/assumptions.md), [moderation rules](docs/forum-rules.md) |
| Why it is built this way | [Architecture decisions](docs/decisions/README.md) |
| How fast it is | [Capacity](docs/capacity.md), [load test](tests/load/README.md) |
| How to run it | [Operations](docs/operations.md), [Kubernetes](deploy/README.md), [Google Cloud deployment](terraform/README.md) |
| How to change it | [Contributing](CONTRIBUTING.md), [roadmap](docs/roadmap.md) |

Licensed under the [MIT License](LICENSE).
