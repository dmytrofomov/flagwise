# Kubernetes

The [Helm chart](chart) runs the four services and PgBouncer. PostgreSQL and RabbitMQ stay outside it. [ADR 0012](../docs/decisions/0012-kubernetes.md) explains the choices. Today the chart runs on a local cluster only; staging still uses [virtual machines](../terraform/README.md).

## Run it locally

Install Docker, PowerShell 7, kubectl, [kind](https://kind.sigs.k8s.io/) 0.33 and [Helm](https://helm.sh/). The cluster has three workers that stand in for three zones and needs about 8 GB of memory. Besides the services it runs three [PostgreSQL](kind/postgres.yaml) instances, managed by [CloudNativePG](https://cloudnative-pg.io/), and three [RabbitMQ](kind/rabbitmq.yaml) nodes.

```powershell
pwsh -File ./deploy/kind/up.ps1
pwsh -File ./demo.ps1 -PortBase 5200
```

Run `up.ps1` again after a code change. It rebuilds the images and replaces pods one at a time. The services listen on `127.0.0.1`, ports 5201 to 5204, so the Compose stack can run at the same time.

```powershell
kubectl --context kind-flagwise -n flagwise get pods,hpa
python tests/kubernetes/resilience.py
kind delete cluster --name flagwise
```

The last command deletes the cluster and its data.

## What the resilience test checks

The [test](../tests/kubernetes/resilience.py) registers users at a steady rate while it disrupts the cluster. Every accepted user must then be able to post, which proves that the event from Accounts reached Posts. Every queue must also be empty again with its consumers back.

| Disruption | Failed requests allowed |
| --- | --- |
| Rolling restart of all services and PgBouncer | 0 |
| Every pod evicted from a node with a PostgreSQL replica and a RabbitMQ node | 0 |
| One Accounts pod killed without a grace period | 10, those in flight |
| `SIGKILL` for each of the three RabbitMQ nodes in turn | 0 |
| Every pod evicted from the node with the PostgreSQL primary | Any, for at most 30 s |
| PostgreSQL primary killed and its pod removed | Any, for at most 30 s |

While PostgreSQL changes its primary, writes fail because there is nowhere to store them. Locally this took 4 to 7 seconds for an eviction and about 17 seconds after a kill.

It also checks that Reports reaches PgBouncer but cannot reach Accounts. It does not cut the network, stop a whole machine or lose two PostgreSQL or RabbitMQ nodes at once. Losing two would stop writes.

A cluster created before PostgreSQL and RabbitMQ had three nodes cannot be updated in place. Delete it and run `up.ps1` again.

## Use the chart elsewhere

Set these [values](chart/values.yaml):

- `image.registry` and a digest for each image.
- `postgres.host` and `rabbitmq.host`, with the matching `networkPolicy` peers.
- `postgres.maxConnections`. The chart refuses to render if all replicas together could open more.

Create one Secret per service, named `<release>-<service>`, with the keys `db-password` and `rabbitmq-password`.
