# Flagwise

Flagwise is an event-driven forum moderation system built with .NET 11, EF Core, PostgreSQL, Wolverine and RabbitMQ. By default, five distinct reporters with valid reports trigger an account block. Each reporter counts once per author across all posts.

## Run the demo

Use Docker Compose v2 and PowerShell 7. The default setup runs offline without a model key or a local .NET SDK.

```powershell
docker compose up --build -d
pwsh -File ./demo.ps1
```

Compose runs a migration job before each API starts. The demo creates its own users. To add seven optional sample accounts, run `docker compose run --rm --no-deps accounts seed` after startup.

The [demo](demo.ps1) checks rejection, duplicate prevention and blocking. After the block propagates, writes return `403` and existing posts stay visible. Stop the stack with `docker compose stop`.

> **Local use only.** The APIs trust identity headers. Anyone with access can impersonate users or support staff. Keep ports private and use synthetic data.

## How a report becomes a vote

```mermaid
sequenceDiagram
    participant C as Client
    participant R as Reports
    participant M as Moderation
    participant A as Accounts
    participant P as Posts
    C->>R: POST /reports
    R-->>C: 201 pending
    R--)M: ReportsSubmitted
    M--)R: ReportsAssessed
    alt Fifth distinct valid reporter
        R--)A: UserReportThresholdReached
        A--)P: UsersBlocked
        A--)R: UsersBlocked
    end
```

See the [system design](docs/system-design.md), [reporting policy](docs/assumptions.md) and [architecture decisions](docs/decisions/README.md).

## Local API

Send JSON for writes. Use `X-User-Id: <guid>` for posts and reports and `X-Role: Support` for the report summary. Check `GET /health/ready` before sending traffic. See [health and shutdown](docs/operations.md#health-and-shutdown) for all probes.

| Service | Port | Routes |
| --- | --- | --- |
| Accounts | 5101 | `POST /users { userName }`, `GET /users`, `GET /users/{id}` |
| Posts | 5102 | `POST /posts { content }`, `GET /posts`, `GET /posts/{id}` |
| Reports | 5103 | `POST /reports { postId, reason }`, `GET /users/{id}/reports` |
| Moderation | 5104 | `GET /rules` |

## Evaluate moderation

The offline assessor catches repeated links and credentials in URLs. It misses direct threats. [Reproduce the baseline](docs/ai-roadmap.md#reproduce-the-baseline) or [configure a model](docs/forum-rules.md#optional-model-endpoint).

## Development

[Roadmap](docs/roadmap.md) · [Build and test](CONTRIBUTING.md) · [Operations](docs/operations.md) · [Google Cloud deployment](terraform/README.md)
