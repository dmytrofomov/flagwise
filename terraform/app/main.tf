# The service VM runs the four APIs. A disposable data VM runs PostgreSQL and PgBouncer, and a
# disposable broker VM runs RabbitMQ (ADR 0010).

locals {
  registry_host = "${var.region}-docker.pkg.dev"
  registry      = "${local.registry_host}/${var.project_id}/${google_artifact_registry_repository.images.repository_id}"
  network_tag   = var.name_prefix
  db_tag        = "${var.name_prefix}-db"
  mq_tag        = "${var.name_prefix}-mq"
  data_ports    = ["5432", "6432"]
  broker_ports  = ["5672"]
  service_ports = ["5101", "5102", "5103", "5104"]
  # Only IAP TCP forwarding can reach the VM.
  iap_range = "35.235.240.0/20"

  compose = length(var.image_digests) == 0 ? "" : templatefile("${path.module}/docker-compose.gcp.yml.tftpl", {
    registry                   = local.registry
    image_digests              = var.image_digests
    data_host                  = var.data_host_ip
    broker_host                = var.broker_host_ip
    moderation_base_url        = var.moderation_base_url
    moderation_model           = var.moderation_model
    moderation_timeout_seconds = var.moderation_timeout_seconds
  })

  data_compose = var.pgbouncer_digest == "" ? "" : templatefile("${path.module}/docker-compose.db.yml.tftpl", {
    registry         = local.registry
    pgbouncer_digest = var.pgbouncer_digest
  })

  # A template only for its $${} escapes; the broker needs no Terraform values.
  broker_compose = templatefile("${path.module}/docker-compose.mq.yml.tftpl", {})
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
      tag_state  = "UNTAGGED"
      older_than = "2592000s" # Retain tagged releases for restarts and rollback.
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
    ports    = concat(["22"], local.service_ports)
  }
}

# The service VM's tag reaches PostgreSQL and PgBouncer on the data VM; nothing else does.
resource "google_compute_firewall" "data" {
  name        = "${var.name_prefix}-allow-data"
  network     = google_compute_network.this.id
  direction   = "INGRESS"
  source_tags = [local.network_tag]
  target_tags = [local.db_tag]

  allow {
    protocol = "tcp"
    ports    = local.data_ports
  }
}

# The service VM's tag reaches RabbitMQ on the broker VM; nothing else does.
resource "google_compute_firewall" "broker" {
  name        = "${var.name_prefix}-allow-broker"
  network     = google_compute_network.this.id
  direction   = "INGRESS"
  source_tags = [local.network_tag]
  target_tags = [local.mq_tag]

  allow {
    protocol = "tcp"
    ports    = local.broker_ports
  }
}

# SSH over IAP to the data and broker VMs.
resource "google_compute_firewall" "iap_ssh_data" {
  name          = "${var.name_prefix}-allow-iap-ssh-data"
  network       = google_compute_network.this.id
  direction     = "INGRESS"
  source_ranges = [local.iap_range]
  target_tags   = [local.db_tag, local.mq_tag]

  allow {
    protocol = "tcp"
    ports    = ["22"]
  }
}

resource "google_compute_address" "data_internal" {
  name         = "${var.name_prefix}-db-internal"
  region       = var.region
  subnetwork   = google_compute_subnetwork.this.id
  address_type = "INTERNAL"
  address      = var.data_host_ip
}

resource "google_compute_address" "broker_internal" {
  name         = "${var.name_prefix}-mq-internal"
  region       = var.region
  subnetwork   = google_compute_subnetwork.this.id
  address_type = "INTERNAL"
  address      = var.broker_host_ip
}

resource "google_compute_address" "this" {
  name   = var.name_prefix
  region = var.region
}

# ---------- Former data disk ----------

# Staging data moved to the disposable data VM (ADR 0010). Terraform forgets the old disk and its
# snapshot schedule without deleting them; delete the disk and snapshots by hand when no longer needed.
removed {
  from = google_compute_disk_resource_policy_attachment.data
  lifecycle {
    destroy = false
  }
}

removed {
  from = google_compute_disk.data
  lifecycle {
    destroy = false
  }
}

removed {
  from = google_compute_resource_policy.daily_snapshot
  lifecycle {
    destroy = false
  }
}

# ---------- Data VM ----------

resource "google_compute_instance" "data" {
  name                      = "${var.name_prefix}-db"
  machine_type              = var.data_machine_type
  zone                      = var.zone
  tags                      = [local.db_tag]
  allow_stopping_for_update = true

  # The data is disposable: it lives on this boot disk and goes with the VM.
  boot_disk {
    initialize_params {
      image = "ubuntu-os-cloud/ubuntu-2404-lts-amd64"
      size  = var.data_boot_disk_gb
      type  = "pd-balanced"
    }
  }

  network_interface {
    subnetwork = google_compute_subnetwork.this.id
    network_ip = google_compute_address.data_internal.address
    # An ephemeral external address only for image pulls; the firewall admits no outside traffic.
    access_config {}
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

  lifecycle {
    precondition {
      condition     = var.pgbouncer_digest != ""
      error_message = "A PgBouncer image digest is required before provisioning the data VM."
    }
  }

  metadata = {
    enable-oslogin = "TRUE"
    startup-script = templatefile("${path.module}/db-startup.sh.tftpl", {
      project_id          = var.project_id
      registry_host       = local.registry_host
      db_passwords_secret = google_secret_manager_secret.db_passwords.secret_id
      init_databases_b64  = filebase64("${path.module}/../../docker/postgres/init-databases.sh")
      reset_data_b64      = filebase64("${path.module}/../../docker/reset-data/reset-data.sh")
      compose_b64         = base64encode(local.data_compose)
    })
  }

  depends_on = [
    google_artifact_registry_repository_iam_member.vm_pulls,
    google_secret_manager_secret_iam_member.vm_reads,
    google_secret_manager_secret_version.db_passwords,
  ]
}

# ---------- Broker VM ----------

resource "google_compute_instance" "broker" {
  name                      = "${var.name_prefix}-mq"
  machine_type              = var.broker_machine_type
  zone                      = var.zone
  tags                      = [local.mq_tag]
  allow_stopping_for_update = true

  # Queued messages are disposable: they live on this boot disk and go with the VM.
  boot_disk {
    initialize_params {
      image = "ubuntu-os-cloud/ubuntu-2404-lts-amd64"
      size  = 20
      type  = "pd-balanced"
    }
  }

  network_interface {
    subnetwork = google_compute_subnetwork.this.id
    network_ip = google_compute_address.broker_internal.address
    # An ephemeral external address only for image pulls; the firewall admits no outside traffic.
    access_config {}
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

  metadata = {
    enable-oslogin = "TRUE"
    startup-script = templatefile("${path.module}/mq-startup.sh.tftpl", {
      project_id      = var.project_id
      rabbitmq_secret = google_secret_manager_secret.rabbitmq_password.secret_id
      reset_data_b64  = filebase64("${path.module}/../../docker/reset-data/reset-data.sh")
      compose_b64     = base64encode(local.broker_compose)
    })
  }

  depends_on = [
    google_secret_manager_secret_iam_member.vm_reads,
    google_secret_manager_secret_version.rabbitmq_password,
  ]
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

  lifecycle {
    precondition {
      condition     = length(var.image_digests) == 4
      error_message = "A complete release manifest is required before provisioning the VM."
    }
  }

  metadata = {
    enable-oslogin = "TRUE"
    startup-script = templatefile("${path.module}/startup.sh.tftpl", {
      project_id          = var.project_id
      registry_host       = local.registry_host
      data_host           = var.data_host_ip
      broker_host         = var.broker_host_ip
      rabbitmq_secret     = google_secret_manager_secret.rabbitmq_password.secret_id
      db_passwords_secret = google_secret_manager_secret.db_passwords.secret_id
      moderation_secret   = google_secret_manager_secret.moderation_api_key.secret_id
      compose_b64         = base64encode(local.compose)
    })
  }

  depends_on = [
    google_artifact_registry_repository_iam_member.vm_pulls,
    google_secret_manager_secret_iam_member.vm_reads,
    google_secret_manager_secret_version.rabbitmq_password,
    google_secret_manager_secret_version.db_passwords,
    google_compute_instance.data,
    google_compute_instance.broker,
  ]
}
