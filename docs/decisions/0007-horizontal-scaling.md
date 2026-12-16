# ADR 0007 · Cloud-agnostic deployment and horizontal scaling

**Proposed.** Scale each service independently using the same tested image on every compatible host. [Private staging](../../terraform/README.md) runs one or two identical VMs with all four services ([ADR 0011](0011-staging-autoscaling.md)). [Migration jobs](../operations.md#upgrade-a-database) run separately. [Health probes and shutdown](../operations.md#health-and-shutdown) follow the lifecycle contract below.

## Deployment contract

| Concern | Target |
| --- | --- |
| Release | Promote one non-root OCI image per service by digest. Keep networking, identity, routing and secret delivery in infrastructure configuration. PostgreSQL and RabbitMQ remain required. Plan data migration separately. |
| Configuration | Validate .NET options at startup. Inject `ASPNETCORE_HTTP_PORTS`, `ConnectionStrings__Db`, `RabbitMq__*` and assessor settings at runtime. Send structured logs to stdout and telemetry through OTLP. |
| Initialization | Separate migration privileges from runtime access and serialize deployments to each database. |
| Lifecycle | Expose `/health/startup`, `/health/live` and `/health/ready`. Check schema and dependencies for readiness. Keep liveness local. On `SIGTERM`, withdraw readiness, stop accepting work and drain within a deadline. |
| State | Allow replacement without local files or session affinity. Replicas share their service database and queue, with distinct node IDs. Isolate environments. Persist caller-scoped idempotency keys before retrying HTTP creates. |

## Background processing

- **Reports.** [Reconciliation](../../src/Services/Reports/Reports.Api/Features/ReconcileReports/ReportReconciler.cs) rechecks eligibility and the observed timestamp in a conditional EF update. The winner records database time and enqueues the retry in one transaction. Rollback leaves the record eligible.
- **Moderation.** Keep leases and configuration bindings from [ADR 0002](0002-moderation.md). Scale on the count and age of due PostgreSQL jobs, excluding active leases and delayed retries. Cap provider concurrency, request rate and spend across replicas.
- **Hosting.** Require background processing even without HTTP traffic. Keep one combined host until measurements justify separate `Api` and `Worker` modes in the same image. Assign consumers, outbox dispatch, reconciliation and assessment explicitly when splitting.

## Capacity and availability

Start with fixed replicas across zones behind a private load balancer. Evaluate managed VM groups first. Consider Kubernetes and HPA or KEDA only if scheduling or scaling demands justify the operational cost.

- Reserve capacity for a zone outage and rolling updates. Use highly available PostgreSQL with backups and point-in-time recovery. Spread [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues) across three nodes in separate zones.
- Give each workload one scaling policy. Combine CPU and HTTP concurrency with backlog per replica and oldest eligible work age. Limit prefetch, apply jittered backoff and slow scale-in. Monitor contention on popular authors.
- Budget `(max replicas + rollout surge) × pool limits` across all workloads per database instance, including Wolverine. Reserve connections for operations and migrations. [ADR 0008](0008-connection-pooling.md) routes EF through PgBouncer and keeps Wolverine storage direct.
- Bound outbox growth during outages. Define and test a [policy](../assumptions.md) for stale block projections before rejecting writes. Keep schema and events compatible with adjacent releases until old consumers and queued payloads drain.

The [roadmap](../roadmap.md#2-cloud-operations) lists the evidence still missing.
