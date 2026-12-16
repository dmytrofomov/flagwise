# ADR 0012 · Kubernetes for the services

**Accepted for local use; proposed for Google Cloud.** The four services and PgBouncer run from one [Helm chart](../../deploy/README.md). Staging stays on [virtual machines](0011-staging-autoscaling.md) until the chart passes the same load test on GKE.

## Context

Staging sustains 2300 reports per second, so this change is not about throughput. The VM design has other limits:

- All four services scale together, and a new VM takes minutes to serve.
- Every host is in one zone.
- Every service VM can read every service's passwords.
- Releases depend on our own scripts over SSH.

## Decision

| Concern | Decision |
| --- | --- |
| Scaling | Each service has two to three pods and its own autoscaler at 60% of requested CPU |
| Releases | Migrations run first as Helm hooks. Pods are then replaced one at a time, none unavailable |
| Zones | Pods prefer different zones and nodes, but still start when a zone is gone. A disruption budget lets maintenance remove one pod at a time |
| Network | Everything is denied except listed routes. Services cannot call each other, which enforces [service boundaries](0001-service-boundaries.md) |
| Pods | Non-root user, read-only file system, no capabilities, no Kubernetes API token. The namespace enforces the `restricted` standard |
| Secrets | One Secret per service. Only PgBouncer reads all four database passwords |
| Health | Liveness ignores PostgreSQL and RabbitMQ, because a restart cannot repair them. Readiness checks both |
| State | PostgreSQL and RabbitMQ are not in the chart. The local cluster runs three instances of each |

### Connection budget

Each pod can open eleven direct PostgreSQL connections: ten for Wolverine storage and one advisory lock. With three pods per service, one more during a rollout, two PgBouncer pods with pools of 12 and 30 in reserve, the total is 302 of 320. The chart fails to render above the limit, as [ADR 0008](0008-connection-pooling.md) requires.

### Stopping PgBouncer

On `SIGTERM`, PgBouncer waits for clients to disconnect. The services kept their connections for longer than the grace period, so Kubernetes cut them, and one request in 2665 failed during a node drain. The services now renew connections every 30 seconds, and PgBouncer has 60 seconds to stop. The [resilience test](../../tests/kubernetes/resilience.py) covers this.

### Three PostgreSQL instances

CloudNativePG runs one primary and two replicas in different zones. An operator is worth its cost here: choosing a new primary safely is hard to write and to test.

- A commit waits until one replica has stored it. Without any replica, writes stop rather than risk a loss.
- Only a replica known to hold every confirmed commit can become the primary.
- Connections need TLS, and each role can open only its own database. Clients do not verify the server certificate yet.
- The services and PgBouncer use the name `postgres-rw`, which always points at the primary.

Writes fail while the primary changes. A client must retry, and a request that got an error may still have been stored. There are no backups locally; replicas do not protect against deleted data.

On Google Cloud, Cloud SQL is the first choice because it includes backups and failover. The local operator shows that the services survive a failover either way.

### Three RabbitMQ nodes

Every event queue is a quorum queue, so RabbitMQ stores it on three nodes and confirms a message once two have it. The nodes must run in different zones, unlike the services, because two in one zone would lose the majority together. A node that is asked to stop first waits until the queues can spare it, and a disruption budget lets only one stop at a time.

The manifest uses the official image and its own peer discovery, without an operator. An operator would add automated upgrades and user management; reconsider it for GKE.

While one node is down, its clients reconnect to another. The outbox holds unsent events, and the inbox discards messages that arrive twice.

## Consequences

- Two pods of each service use more memory than one VM with all four processes. Expect lower throughput on the same number of CPUs.
- CPU does not show a moderation backlog caused by slow inference. Add queue length as a scaling signal before enabling a remote model.
- Start-up compilation uses a lot of CPU, so a release can briefly add a third pod.
- Services share one RabbitMQ user. Separate users would limit what a compromised service can read.
- Synchronous replication adds a network round trip to every commit. Its effect on throughput is not measured.
- Traffic to RabbitMQ and from the services to PgBouncer is not encrypted yet.

## Before GKE

1. A managed PostgreSQL with a standby in another zone and tested restores.
2. The three RabbitMQ nodes on replicated or zonal disks, with upgrades rehearsed.
3. TLS to both with verified certificates, and secrets from Secret Manager.
4. Dashboards and alerts.
5. The load test, plus loss of a node, a zone and the primary database under load.
