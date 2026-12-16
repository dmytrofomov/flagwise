# Kubernetes

The [Helm chart](chart) runs the four services and PgBouncer. PostgreSQL and RabbitMQ stay outside it. [ADR 0012](../docs/decisions/0012-kubernetes.md) explains the choices. Today the chart runs on a local cluster only; staging still uses [virtual machines](../terraform/README.md).

## Run it locally

Install Docker, PowerShell 7, kubectl, [kind](https://kind.sigs.k8s.io/) 0.33 and [Helm](https://helm.sh/). The cluster has three workers that stand in for three zones and needs about 7 GB of memory.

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
| Every pod evicted from one node, including a RabbitMQ node | 0 |
| One Accounts pod killed without a grace period | 10, those in flight |
| `SIGKILL` for each of the three RabbitMQ nodes in turn | 0 |

It also checks that Reports reaches PgBouncer but cannot reach Accounts. It does not stop PostgreSQL, which has one pod here, or two RabbitMQ nodes at once, which would stop the queues.

A cluster created before RabbitMQ had three nodes cannot be updated in place. Delete it and run `up.ps1` again.

## Use the chart elsewhere

Set these [values](chart/values.yaml):

- `image.registry` and a digest for each image.
- `postgres.host` and `rabbitmq.host`, with the matching `networkPolicy` peers.
- `postgres.maxConnections`. The chart refuses to render if all replicas together could open more.

Create one Secret per service, named `<release>-<service>`, with the keys `db-password` and `rabbitmq-password`.
