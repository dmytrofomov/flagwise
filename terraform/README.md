# Deploy to Google Cloud with Terraform

The optional [deployment workflow](../.github/workflows/deploy.yml) runs the four APIs on an autoscaled group of service VMs ([ADR 0011](../docs/decisions/0011-staging-autoscaling.md)), PostgreSQL and PgBouncer on a data VM, and RabbitMQ on a broker VM ([ADR 0010](../docs/decisions/0010-staging-data-host.md)). Artifact Registry stores the images. Staging data is disposable: it lives on the data and broker VMs' boot disks and is lost when a VM is replaced. The service, data and broker VMs read credentials from Secret Manager at startup.

For scaling beyond one zone, see [ADR 0007](../docs/decisions/0007-horizontal-scaling.md).

Keep the APIs private. Anyone able to reach them can supply an identity or support role. Every VM except the load driver has an external IP for egress. The only configured ingress is IAP for SSH on every VM and for the four API ports on the service VMs, Google's health checkers and the load driver for those API ports, and PostgreSQL, PgBouncer and RabbitMQ from the service VMs' network tag. This is a single-zone synthetic staging stack.

## Layout

| Folder | What | Applied by | State |
|---|---|---|---|
| `bootstrap/` | APIs, state bucket, VM and deployer service accounts, keyless GitHub login (Workload Identity Federation) | Project administrator, once | Local file, git-ignored |
| `app/` | Artifact Registry, secrets, network and firewall, service VM group with autoscaler and internal load balancer, data and broker VMs with fixed internal addresses, load driver VM | GitHub Actions (or you) | GCS bucket from `bootstrap/` |

Bootstrap owns project IAM. The deployer has broad compute, registry and secret privileges. Use a dedicated project and protect the GitHub staging environment.

## One-time setup

Use a billing-enabled project, [gcloud](https://cloud.google.com/sdk/docs/install) and Terraform 1.9 or later. Review costs for compute, storage and networking before applying. Protect both state files as sensitive data.

1. Log in for Terraform:

   ```
   gcloud auth application-default login
   ```

2. Apply the bootstrap. Copy `bootstrap/terraform.tfvars.example` to `terraform.tfvars` and fill in
   the project and the GitHub repository, then:

   ```
   cd terraform/bootstrap
   terraform init
   terraform apply
   ```

3. Create a GitHub environment named `staging`, restrict deployment to `main` and configure reviewers. Set these GitHub Actions repository variables.

   | Variable | Value |
   |---|---|
   | `GCP_PROJECT_ID` | your project ID |
   | `GCP_REGION` | `europe-central2` (or your region) |
   | `GCP_ZONE` | `europe-central2-a` (or a zone in that region) |
   | `GCP_WIF_PROVIDER` | `terraform output -raw workload_identity_provider` |
   | `GCP_DEPLOYER_SA` | `terraform output -raw deployer_service_account` |
   | `TF_STATE_BUCKET` | `terraform output -raw state_bucket` |

4. Protect the deployment workflow on `main`. Workload Identity Federation checks the repository, ref, workflow and environment. The workflow uses offline moderation. Keep sample data synthetic.

## Deploy

Dispatch **Deploy to Google Cloud** on `main`. Select `all` for the first release. For later releases, select the API to rebuild. A run applies the full Terraform configuration, so review unrelated configuration changes before dispatch. Runs are serialized.

Check [message compatibility](../docs/operations.md#changing-message-formats) before choosing a single-service release or rollback.

1. Read the previous digest map from state. Bootstrap Artifact Registry if needed. Build and push [PgBouncer](../docker/pgbouncer) and only the selected services. Save `previous.json`, `release.json` and `pgbouncer.txt` in the `staging-revisions` artifact. The APIs reach PostgreSQL through PgBouncer for EF and directly for Wolverine storage and migrations ([ADR 0008](../docs/decisions/0008-connection-pooling.md)).
2. Run the promoted PgBouncer and API digests with matching migration jobs in a disposable Compose project. Verify running revisions, [the report-to-block flow](../demo.ps1), broker recovery and [database restore](../tests/deployment/recovery.py).
3. Apply the saved plan, which also starts stopped data and broker VMs. Run their startup over IAP. Wait for the group to stabilize, then verify image references and readiness on every VM. Each backend must report exactly those VMs healthy. A running load driver probes all four private forwarding ports. The workflow warns and skips this probe when the driver is stopped. Repeat the synthetic flow over IAP on one VM. It creates persistent synthetic records.

A Terraform output describes desired state. A failed post-deployment check requires investigation before another release. On first provisioning, verify reboot recovery separately by repeating the checks after a controlled VM restart.

### Roll back one API

Check [schema and event compatibility](../docs/operations.md#upgrade-a-database). Find the last verified digest for that service in a successful run's `release.json`. Dispatch the same workflow with that service and its full `sha256:â€¦` digest. The workflow skips the build and repeats verification. Keep other services pinned. This does not undo migrations, data writes or infrastructure changes. If incompatible, deploy a forward fix.

## Use it

Use the generated IAP commands to forward local ports 5101â€“5104. Replace `SERVICE_VM` with a current VM name.

```
cd terraform/app
terraform output list_service_vms_command
terraform output iap_tunnel_commands
```

Run each tunnel for ports 5101â€“5104 in its own terminal. Then run `./demo.ps1` from the repository root against an isolated demo deployment. The RabbitMQ management UI binds to loopback on the broker VM, `forum-reports-mq`. Forward it through SSH instead, replacing the project and zone as needed.

```sh
gcloud compute ssh forum-reports-mq --project PROJECT_ID --zone europe-central2-a --tunnel-through-iap -- -N -L 127.0.0.1:15672:127.0.0.1:15672
```

The management user is `forum`. The password is in Secret Manager (`forum-reports-rabbitmq-password`). Open `psql` on the data VM, `forum-reports-db`, with `sudo docker compose -f /opt/forum-reports-db/docker-compose.yml exec postgres psql -U forum`.

To empty every queue and database while the services keep running, run the command from `terraform output data_reset_command`. It runs [`reset-data.sh`](../docker/reset-data/reset-data.sh) on the broker VM, then on the data VM. The script keeps the schema and Wolverine's node tables.

## Pause staging

The autoscaler replaces service VMs that are stopped by hand, so turn it off and empty the group first.

```sh
gcloud compute instance-groups managed stop-autoscaling forum-reports-api --zone europe-central2-a
gcloud compute instance-groups managed resize forum-reports-api --size 0 --zone europe-central2-a
gcloud compute instances stop forum-reports-db forum-reports-mq forum-reports-driver --zone europe-central2-a
```

Disks and load balancer rules are still charged. To resume, dispatch the deployment workflow. It starts the data and broker VMs and turns the autoscaler back on. Start the load driver by hand when needed.

## Run Terraform locally

After the first deployment, copy [the app variables](app/terraform.tfvars.example) to `terraform/app/terraform.tfvars` and match the workflow settings. In Bash, set `TF_STATE_BUCKET` to the bootstrap output and run from the repository root.

```sh
cd terraform/app
terraform init -backend-config="bucket=$TF_STATE_BUCKET"
export TF_VAR_image_digests="$(terraform output -json image_digests)"
export TF_VAR_pgbouncer_digest="$(terraform output -raw pgbouncer_digest)"
terraform plan
```

## Operating notes

- Inspect startup with `sudo journalctl -u google-startup-scripts`. For service logs use `sudo docker compose -f /opt/forum-reports/docker-compose.yml logs -f reports` on a service VM.
- PostgreSQL stores data under `/var/lib/forum-data` on the data VM's boot disk, RabbitMQ under `/var/lib/forum-mq` on the broker VM's, both without snapshots. Replacing the data VM starts empty databases; the next deploy migrates them. A service VM's start-up waits up to ten minutes for each port on the data and broker VMs.
- Changing a secret alone does not rotate existing database or broker accounts. Coordinate changes in PostgreSQL or RabbitMQ with Secret Manager and the consuming services. Preserve queues and verify delivery after rotation.
- Tagged revisions are retained. Review storage costs and prune only versions outside the deployed and rollback sets.
- The former `forum-reports-data` disk and its snapshot schedule are no longer managed by Terraform. Delete them in the console or with `gcloud compute disks delete forum-reports-data --zone europe-central2-a` when no longer needed. Remove application resources before bootstrap resources. Check retained disks, snapshots and state buckets for ongoing charges.
