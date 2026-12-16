# Contributing to Flagwise

Start with the [local demo](README.md#run-the-demo) and [reporting rules](docs/assumptions.md). Keep a change focused on one observable outcome.

## Fast checks

Run the [core rules](tests/ForumReports.Tests/CoreTests.cs) and [architecture checks](tests/ForumReports.Tests/ArchitectureTests.cs) with the .NET 11 SDK alone. These tests need no database, broker or model key.

```sh
dotnet test ForumReports.slnx --filter "FullyQualifiedName~CoreTests|FullyQualifiedName~ArchitectureTests"
```

Follow [ADR 0001](docs/decisions/0001-service-boundaries.md) when adding a use case. Test decisions in the core and exercise database guarantees with the integration suite.

## Build and test

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and Docker Compose v2. Run from the repository root. Check `dotnet --version` against [global.json](global.json). The repository accepts stable 11.0 SDKs from 11.0.101 onward. Run `dotnet tool restore` before using `dotnet ef`.

```sh
docker compose up -d --wait postgres rabbitmq
dotnet restore ForumReports.slnx --locked-mode
dotnet format ForumReports.slnx --verify-no-changes --no-restore
dotnet build ForumReports.slnx --configuration Release --no-restore
dotnet test ForumReports.slnx --configuration Release --no-build
dotnet test tests/ForumReports.BrokerTests --configuration Release -p:RestoreLockedMode=true --filter "Category!=Scale"
dotnet test tests/ForumReports.BrokerTests --configuration Release --no-build --filter "Category=Scale"
```

The main suite runs all four APIs in process with Wolverine local queues and a test-only bridge between hosts. The separate broker project exercises real RabbitMQ. Both create and drop isolated PostgreSQL databases. Use a disposable local server. The Compose defaults are `forum` / `forum-local-dev` on `127.0.0.1` with ports `5432` and `5672`. RabbitMQ management listens on `15672`.

Use `docker compose stop` when finished. Compose runs separate [migration jobs](docs/operations.md#upgrade-a-database). Test changes on empty and populated databases. **`docker compose down -v` deletes local volumes and their data.**

### Multi-process scaling

The [scale test](tests/ForumReports.BrokerTests/Scale/ScaleTests.cs) runs the built APIs on ephemeral loopback ports with production Wolverine coordination, isolated databases and a unique RabbitMQ queue prefix. Allow up to eight API processes. A local HTTP stub holds four concurrent assessments. No external model or key is needed.

The test waits for the real 75-second lease after killing one Moderation process. Linux sends SIGTERM to the other retiring processes. Windows stops them forcibly. The test checks correctness under traffic. Capacity and throughput require a separate [load test](tests/load/README.md).

To send EF traffic through PgBouncer as staging does ([ADR 0008](docs/decisions/0008-connection-pooling.md)), start it with `docker compose up -d pgbouncer` and set `Postgres__PooledConnectionString` to `Host=127.0.0.1;Port=6432;Username=forum;Password=forum-local-dev`. Migrations and Wolverine storage stay on the direct connection. CI runs the scale test this way.

### Connection pressure on Windows

Run the service and broker suites sequentially. The tests disable PostgreSQL pooling for disposable databases. If Npgsql reports “Only one usage of each socket address” during repeated runs, check `(netstat -an -p tcp | Select-String TIME_WAIT).Count` in PowerShell. Let connections expire before retrying.

### Slow disk checkpoints on Docker Desktop

If PostgreSQL logs show long checkpoints during `DROP DATABASE` and the tests time out, use a disposable PostgreSQL 18 instance backed by memory. Leave the Compose broker running. In a fresh PowerShell session, run the following and wait for `pg_isready` to report that the server accepts connections.

```powershell
docker run --rm -d --name flagwise-test-pg --tmpfs /var/lib/postgresql:rw,size=3g -e POSTGRES_USER=forum -e POSTGRES_PASSWORD=forum-local-dev -p 127.0.0.1:55432:5432 postgres:18
$env:Postgres__ConnectionString = 'Host=127.0.0.1;Port=55432;Username=forum;Password=forum-local-dev'
docker exec flagwise-test-pg pg_isready -h 127.0.0.1 -U forum -d postgres
```

Repeat both test commands above in that session. Run `docker stop flagwise-test-pg` afterwards and close the session. This discards the temporary test databases without touching the Compose volume.

## Review a change

| Change | Evidence |
| --- | --- |
| Behavior | Reproduce the failure, add a regression test and update [policy](docs/assumptions.md) if a rule changes. |
| Database or delivery | Inspect [transaction boundaries](docs/decisions/0003-ef-core-and-sql.md), generated SQL and affected rows. Test races on PostgreSQL and delivery changes on RabbitMQ. Include recovery and rollback steps. |
| Moderation | Run [parser](tests/ForumReports.Tests/LlmAssessorTests.cs) and [injection](tests/ForumReports.Tests/PromptInjectionTests.cs) tests. Compare assessors on [identical inputs](docs/ai-roadmap.md). Distinguish simulated responses from live measurements. |
| Deployment | Keep the [cloud template](terraform/app/docker-compose.gcp.yml.tftpl) and the [Helm chart](deploy/README.md) aligned with Compose. Preserve local loopback bindings and private VM access. |

For AI-assisted work, provide a minimal synthetic example and the [repository constraints](AGENTS.md). Keep private discussions, user content, provider transcripts and secrets out of prompts and commits. Review generated migrations, external calls and deployment changes before execution.

Inspect the diff for weakened assertions, sensitive logs and dependency changes. Keep package versions in `Directory.Packages.props` and review lock files. Record lasting trade-offs in the relevant [ADR](docs/decisions/README.md). Include the outcome, commands run, failures and skipped checks in the pull request.
