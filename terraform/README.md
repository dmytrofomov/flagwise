# Deploy to Google Cloud with Terraform

The optional [deployment workflow](../.github/workflows/deploy.yml) runs the four APIs, PostgreSQL and RabbitMQ on one Compute Engine VM. Artifact Registry stores the images. A separate data disk survives VM replacement. The VM reads credentials from Secret Manager at startup.

For future multi-replica deployments, see [ADR 0007](../docs/decisions/0007-horizontal-scaling.md).

Keep the APIs private. Anyone able to reach them can supply an identity or support role. The default firewall permits access through IAP.

## Layout

| Folder | What | Applied by | State |
|---|---|---|---|
| `bootstrap/` | APIs, state bucket, VM and deployer service accounts, keyless GitHub login (Workload Identity Federation) | Project administrator, once | Local file, git-ignored |
| `app/` | Artifact Registry, secrets, network and firewall, static IP, data disk with snapshots, VM | GitHub Actions (or you) | GCS bucket from `bootstrap/` |

The split keeps IAM out of CI's reach: the deployer can change the workload, not its own rights.

## One-time setup

Use a billing-enabled project, [gcloud](https://cloud.google.com/sdk/docs/install) and Terraform 1.9 or later. Review costs for compute, storage, snapshots and networking before applying. Protect both state files as sensitive data.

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

3. In the GitHub repository, under Settings, Secrets and variables, Actions, **Variables**, add:

   | Variable | Value |
   |---|---|
   | `GCP_PROJECT_ID` | your project ID |
   | `GCP_REGION` | `europe-central2` (or your region) |
   | `GCP_ZONE` | `europe-central2-a` (or a zone in that region) |
   | `GCP_WIF_PROVIDER` | `terraform output -raw workload_identity_provider` |
   | `GCP_DEPLOYER_SA` | `terraform output -raw deployer_service_account` |
   | `TF_STATE_BUCKET` | `terraform output -raw state_bucket` |
   | `GCP_ALLOWED_SOURCE_RANGES` | optional, JSON list such as `["203.0.113.10/32"]` |
   | `MODERATION_BASE_URL`, `MODERATION_MODEL` | optional, for a real model |

   None of these is secret, and no service-account key is created.

4. Start offline. After the first deployment, optionally add a version of `forum-reports-moderation-api-key` in Secret Manager, configure the model variables and redeploy. [Drain pending jobs](../docs/operations.md#inference-and-recovery) before changing providers.

## Deploy

The workflow applies changes automatically once triggered. Review repository and branch restrictions, deployer permissions and the Terraform plan first. After deployment, verify readiness and image revisions on all four APIs. Run a synthetic report through blocking and repeat after redeployment and a VM restart.

Run **Deploy to Google Cloud** from the Actions tab on `main`. It builds the four images, tags
them with the commit SHA, pushes them, applies `app/` with that tag, re-runs the VM start-up
script over SSH through IAP and checks `/health/ready` on all four services. Compose gates each API on its [migration job](../docs/operations.md#upgrade-a-database). Demo accounts are opt-in.

Only `main` can deploy: the identity provider refuses tokens from other branches and repositories.

## Use it

The service ports are closed to the internet by default, because the services trust the
`X-User-Id` and `X-Role` headers. Reach them through IAP tunnels, which map them to the same
local ports as `docker compose`:

```
cd terraform/app
terraform output iap_tunnel_commands
```

Run each tunnel for ports 5101–5104 in its own terminal. Then run `./demo.ps1` from the repository root against an isolated demo deployment. The RabbitMQ management UI binds to loopback on the VM. Forward it through SSH instead, replacing the project and zone as needed.

```sh
gcloud compute ssh forum-reports --project PROJECT_ID --zone europe-central2-a --tunnel-through-iap -- -N -L 127.0.0.1:15672:127.0.0.1:15672
```

The management user is `forum`. The password is in Secret Manager (`forum-reports-rabbitmq-password`). PostgreSQL is
not exposed; open `psql` on the VM with `sudo docker compose -f /opt/forum-reports/docker-compose.yml exec postgres psql -U forum`.

Leave `GCP_ALLOWED_SOURCE_RANGES` unset for private access. Enabling direct access exposes the APIs over HTTP to the specified ranges.

## Run Terraform locally

After the first deployment, copy [the app variables](app/terraform.tfvars.example) to `terraform/app/terraform.tfvars` and match the workflow settings. In Bash, set `TF_STATE_BUCKET` to the bootstrap output and run from the repository root.

```sh
cd terraform/app
terraform init -backend-config="bucket=$TF_STATE_BUCKET"
terraform plan -var="image_tag=$(terraform output -raw image_tag)"
```

## Operating notes

- Inspect startup with `sudo journalctl -u google-startup-scripts`. For service logs use `sudo docker compose -f /opt/forum-reports/docker-compose.yml logs -f reports` on the VM.
- PostgreSQL and RabbitMQ store data under `/mnt/data`. The disk has daily snapshots with seven-day retention. Test recovery before relying on them.
- Changing a secret alone does not rotate existing database or broker accounts. Coordinate changes in PostgreSQL or RabbitMQ with Secret Manager and the consuming services. Preserve queues and verify delivery after rotation.
- Before rollback, check [schema and message compatibility](../docs/operations.md). Deploy a compatible earlier `image_tag` and run the `redeploy_command` output.
- Terraform protects the data disk with `prevent_destroy`. Review the destroy plan, back up data and decide what to retain before teardown. Remove application resources before bootstrap resources. Check retained disks, snapshots and state buckets for ongoing charges.
