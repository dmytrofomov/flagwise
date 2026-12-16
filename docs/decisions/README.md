# Architecture decisions

| ADR | Status | Decision |
| --- | --- | --- |
| [0001 · Service boundaries](0001-service-boundaries.md) | Accepted | Four event-driven services, each with a dependency-free core and an API host |
| [0002 · Moderation](0002-moderation.md) | Accepted | Isolate inference, bind each report to a configuration and evaluate candidates offline |
| [0003 · Persistence and messaging](0003-ef-core-and-sql.md) | Accepted | EF Core for state, PostgreSQL for concurrency and Wolverine for delivery. Marten remains conditional. |
| [0007 · Deployment and scaling](0007-horizontal-scaling.md) | Proposed | Reuse immutable images across hosts and verify replica safety before autoscaling |
| [0008 · Connection pooling](0008-connection-pooling.md) | Accepted | EF through PgBouncer in transaction mode, Wolverine storage and migrations direct; keep Wolverine |
| [0009 · Message failure policy](0009-message-failure-policy.md) | Accepted | Retry by failure kind: transient, projection not ready, rejected or unknown |
| [0010 · Staging data host](0010-staging-data-host.md) | Accepted | PostgreSQL and PgBouncer on a disposable data VM, RabbitMQ on a disposable broker VM; full reset on demand |
| [0011 · Staging autoscaling](0011-staging-autoscaling.md) | Accepted | One or two identical service VMs behind an internal load balancer, scaled on CPU |
| [0012 · Kubernetes](0012-kubernetes.md) | Accepted locally | One Helm chart with a scaler, disruption budget and network policy per service; staging stays on VMs until GKE passes the load test |

Numbers 0004–0006 are not used. See [system design](../system-design.md) for running behavior and the [roadmap](../roadmap.md) for planned work.
