# ADR 0001 · Service boundaries and Clean Architecture

**Accepted.** Keep Accounts, Posts, Reports and Moderation independently deployable. Reports can accept submissions while inference is unavailable. The cost is four processes and eventual consistency. A block takes effect in each service as its projection catches up.

## Dependency direction

- Each service owns a database and login. Exchange [events](../../src/BuildingBlocks/Contracts/Events.cs) only. Build local projections instead of calling another service or reading its tables.
- `*.Core` owns decisions, use cases and narrow interfaces. It has no package, project or extra framework references. No service imports another service's core.
- `*.Api` references its own core. It hosts HTTP endpoints, EF Core adapters, event handlers and background work. [BuildingBlocks](../../src/BuildingBlocks) contains shared contracts and messaging configuration only.

## Adding a use case

Start with a [core test](../../tests/ForumReports.Tests/CoreTests.cs). Group the endpoint and adapters by feature. Map outcomes to HTTP in the endpoint and register dependencies in the host.

For example, [ReportService](../../src/Services/Reports/Reports.Core/ReportService.cs) decides whether to accept a report. [ReportSubmissionStore](../../src/Services/Reports/Reports.Api/Features/SubmitReport/ReportSubmissionStore.cs) owns the transaction. The [support query](../../src/Services/Reports/Reports.Api/Features/GetReportSummary/Endpoint.cs) reads EF Core directly. Introduce a port only when policy needs an external operation.

[Build checks](../../Directory.Build.props) and [architecture tests](../../tests/ForumReports.Tests/ArchitectureTests.cs) guard dependencies. Review transaction scope separately under [ADR 0003](0003-ef-core-and-sql.md). Revisit the project split if multiple hosts need different workflows over the same domain.
