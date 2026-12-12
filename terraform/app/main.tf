# One VM runs the Compose stack with a separate data disk for PostgreSQL and RabbitMQ.

locals {
  registry_host = "${var.region}-docker.pkg.dev"
  registry      = "${local.registry_host}/${var.project_id}/${google_artifact_registry_repository.images.repository_id}"
  network_tag   = var.name_prefix
  service_ports = ["5101", "5102", "5103", "5104"]
  # Google's IAP TCP-forwarding range; the only way in when allowed_source_ranges is empty.
  iap_range = "35.235.240.0/20"
}

data "google_service_account" "vm" {
  account_id = "${var.name_prefix}-vm"
}

# ---------- Images ----------

resource "google_artifact_registry_repository" "images" {
  repository_id = var.name_prefix
  location      = var.region
  format        = "DOCKER"
  description   = "Forum Reports service images"

  cleanup_policies {
    id     = "keep-recent"
    action = "KEEP"
    most_recent_versions {
      keep_count = 10
    }
  }

  cleanup_policies {
    id     = "delete-old"
    action = "DELETE"
    condition {
      tag_state  = "ANY"
      older_than = "2592000s" # 30 days; the keep-recent policy wins for the last 10.
    }
  }
}

resource "google_artifact_registry_repository_iam_member" "vm_pulls" {
  repository = google_artifact_registry_repository.images.name
  location   = google_artifact_registry_repository.images.location
  role       = "roles/artifactregistry.reader"
  member     = "serviceAccount:${data.google_service_account.vm.email}"
}

# ---------- Secrets ----------

# Kept in Terraform state as well; the state bucket is private and versioned.
resource "random_password" "rabbitmq" {
  length  = 32
  special = false
}

resource "google_secret_manager_secret" "rabbitmq_password" {
  secret_id = "${var.name_prefix}-rabbitmq-password"
  replication {
    auto {}
  }
}

resource "google_secret_manager_secret_version" "rabbitmq_password" {
  secret      = google_secret_manager_secret.rabbitmq_password.id
  secret_data = random_password.rabbitmq.result
}

# The PostgreSQL superuser and one role per service; init-databases.sh creates the roles.
resource "random_password" "db" {
  for_each = toset(["postgres", "accounts", "posts", "reports", "moderation"])
  length   = 32
  special  = false
}

resource "google_secret_manager_secret" "db_passwords" {
  secret_id = "${var.name_prefix}-db-passwords"
  replication {
    auto {}
  }
}

# PostgreSQL stores the role passwords on first start; changing them later also needs ALTER ROLE.
resource "google_secret_manager_secret_version" "db_passwords" {
  secret      = google_secret_manager_secret.db_passwords.id
  secret_data = join("\n", [for name, password in random_password.db : "${upper(name)}_DB_PASSWORD='${password.result}'"])
}

# Created empty: add a version by hand so the key never enters Terraform state.
resource "google_secret_manager_secret" "moderation_api_key" {
  secret_id = "${var.name_prefix}-moderation-api-key"
  replication {
    auto {}
  }
}

resource "google_secret_manager_secret_iam_member" "vm_reads" {
  for_each = {
    rabbitmq   = google_secret_manager_secret.rabbitmq_password.id
    db         = google_secret_manager_secret.db_passwords.id
    moderation = google_secret_manager_secret.moderation_api_key.id
  }
  secret_id = each.value
  role      = "roles/secretmanager.secretAccessor"
  member    = "serviceAccount:${data.google_service_account.vm.email}"
}

# ---------- Network ----------

resource "google_compute_network" "this" {
  name                    = var.name_prefix
  auto_create_subnetworks = false
}

resource "google_compute_subnetwork" "this" {
  name                     = var.name_prefix
  network                  = google_compute_network.this.id
  region                   = var.region
  ip_cidr_range            = "10.10.0.0/24"
  private_ip_google_access = true
}

resource "google_compute_firewall" "iap" {
  name          = "${var.name_prefix}-allow-iap"
  network       = google_compute_network.this.id
  direction     = "INGRESS"
  source_ranges = [local.iap_range]
  target_tags   = [local.network_tag]

  allow {
    protocol = "tcp"
    ports    = concat(["22", "15672"], local.service_ports)
  }
}

resource "google_compute_firewall" "services" {
  count         = length(var.allowed_source_ranges) > 0 ? 1 : 0
  name          = "${var.name_prefix}-allow-services"
  network       = google_compute_network.this.id
  direction     = "INGRESS"
  source_ranges = var.allowed_source_ranges
  target_tags   = [local.network_tag]

  allow {
    protocol = "tcp"
    ports    = local.service_ports
  }
}

resource "google_compute_address" "this" {
  name   = var.name_prefix
  region = var.region
}

# ---------- Data disk ----------

# Holds every database. Terraform refuses any plan that would delete or replace it: a destroy,
# but also a change of zone or name, which would otherwise swap in an empty disk. Growing it is
# an in-place change. To tear it down on purpose, see terraform/README.md, "Tear down".
resource "google_compute_disk" "data" {
  name = "${var.name_prefix}-data"
  type = "pd-balanced"
  zone = var.zone
  size = var.data_disk_size_gb

  lifecycle {
    prevent_destroy = true
  }
}

resource "google_compute_resource_policy" "daily_snapshot" {
  name   = "${var.name_prefix}-daily-snapshot"
  region = var.region

  snapshot_schedule_policy {
    schedule {
      daily_schedule {
        days_in_cycle = 1
        start_time    = "03:00"
      }
    }
    retention_policy {
      max_retention_days    = 7
      on_source_disk_delete = "KEEP_AUTO_SNAPSHOTS"
    }
  }
}

resource "google_compute_disk_resource_policy_attachment" "data" {
  name = google_compute_resource_policy.daily_snapshot.name
  disk = google_compute_disk.data.name
  zone = var.zone
}

# ---------- VM ----------

resource "google_compute_instance" "this" {
  name                      = var.name_prefix
  machine_type              = var.machine_type
  zone                      = var.zone
  tags                      = [local.network_tag]
  allow_stopping_for_update = true

  boot_disk {
    initialize_params {
      image = "ubuntu-os-cloud/ubuntu-2404-lts-amd64"
      size  = 20
      type  = "pd-balanced"
    }
  }

  attached_disk {
    source      = google_compute_disk.data.id
    device_name = "data" # appears as /dev/disk/by-id/google-data
  }

  network_interface {
    subnetwork = google_compute_subnetwork.this.id
    access_config {
      nat_ip = google_compute_address.this.address
    }
  }

  service_account {
    email  = data.google_service_account.vm.email
    scopes = ["cloud-platform"]
  }

  shielded_instance_config {
    enable_secure_boot          = true
    enable_vtpm                 = true
    enable_integrity_monitoring = true
  }

  # Changing metadata updates the VM in place. A deploy changes image_tag here, then re-runs
  # the script over SSH (see the redeploy_command output); it also runs on every boot.
  metadata = {
    enable-oslogin = "TRUE"
    startup-script = templatefile("${path.module}/startup.sh.tftpl", {
      project_id          = var.project_id
      registry_host       = local.registry_host
      rabbitmq_secret     = google_secret_manager_secret.rabbitmq_password.secret_id
      db_passwords_secret = google_secret_manager_secret.db_passwords.secret_id
      init_databases_b64  = filebase64("${path.module}/../../docker/postgres/init-databases.sh")
      moderation_secret   = google_secret_manager_secret.moderation_api_key.secret_id
      compose_b64 = base64encode(templatefile("${path.module}/docker-compose.gcp.yml.tftpl", {
        registry                   = local.registry
        image_tag                  = var.image_tag
        moderation_base_url        = var.moderation_base_url
        moderation_model           = var.moderation_model
        moderation_timeout_seconds = var.moderation_timeout_seconds
      }))
    })
  }

  depends_on = [
    google_artifact_registry_repository_iam_member.vm_pulls,
    google_secret_manager_secret_iam_member.vm_reads,
    google_secret_manager_secret_version.rabbitmq_password,
    google_secret_manager_secret_version.db_passwords,
  ]
}
