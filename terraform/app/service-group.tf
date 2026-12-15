# Autoscaled service VMs behind an internal load balancer, and the load driver's VM (ADR 0011).

locals {
  group_name = "${var.name_prefix}-api"
  driver_tag = "${var.name_prefix}-driver"
  # Google's health checkers for internal load balancers and managed instance groups.
  health_check_ranges = ["35.191.0.0/16", "130.211.0.0/22"]
  api_ports           = { accounts = "5101", posts = "5102", reports = "5103", moderation = "5104" }
}

# ---------- Service VMs ----------

# Every VM runs all four APIs. Templates are immutable: a release creates a new one, and the group
# replaces its VMs.
resource "google_compute_instance_template" "service" {
  name_prefix  = "${local.group_name}-"
  machine_type = var.machine_type
  tags         = [local.network_tag]

  disk {
    source_image = "ubuntu-os-cloud/ubuntu-2404-lts-amd64"
    disk_size_gb = 20
    disk_type    = "pd-balanced"
    boot         = true
    auto_delete  = true
  }

  network_interface {
    subnetwork = google_compute_subnetwork.this.id
    # An ephemeral external address only for package and image pulls; the firewall admits no outside traffic.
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

  lifecycle {
    create_before_destroy = true

    precondition {
      condition     = length(var.image_digests) == 4
      error_message = "A complete release manifest is required before provisioning the service VMs."
    }
  }
}

# Liveness, not readiness: recreating a VM cannot repair a database or broker outage.
resource "google_compute_health_check" "live" {
  name                = "${local.group_name}-live"
  check_interval_sec  = 10
  timeout_sec         = 5
  healthy_threshold   = 2
  unhealthy_threshold = 6

  http_health_check {
    port         = tonumber(local.api_ports.reports)
    request_path = "/health/live"
  }
}

resource "google_compute_instance_group_manager" "service" {
  name               = local.group_name
  base_instance_name = local.group_name
  zone               = var.zone

  version {
    instance_template = google_compute_instance_template.service.self_link_unique
  }

  # First boot installs Docker, pulls four images and runs the migration jobs.
  auto_healing_policies {
    health_check      = google_compute_health_check.live.id
    initial_delay_sec = 600
  }

  # Add a VM on the new release, then remove an old one.
  update_policy {
    type                  = "PROACTIVE"
    minimal_action        = "REPLACE"
    max_surge_fixed       = 1
    max_unavailable_fixed = 0
  }

  depends_on = [
    google_artifact_registry_repository_iam_member.vm_pulls,
    google_secret_manager_secret_iam_member.vm_reads,
    google_secret_manager_secret_version.rabbitmq_password,
    google_secret_manager_secret_version.db_passwords,
    google_compute_firewall.health_checks,
    google_compute_instance.data,
    google_compute_instance.broker,
  ]
}

resource "google_compute_autoscaler" "service" {
  name   = local.group_name
  zone   = var.zone
  target = google_compute_instance_group_manager.service.id

  autoscaling_policy {
    min_replicas = var.min_replicas
    max_replicas = var.max_replicas
    # Ignore a new VM's CPU while it installs Docker and starts the APIs.
    cooldown_period = 240

    cpu_utilization {
      target = var.cpu_target
    }

    # Remove at most one VM per ten minutes, so a pause between bursts does not drop capacity.
    scale_in_control {
      time_window_sec = 600
      max_scaled_in_replicas {
        fixed = 1
      }
    }
  }

  lifecycle {
    precondition {
      condition     = var.min_replicas <= var.max_replicas
      error_message = "min_replicas must not exceed max_replicas."
    }
  }
}

# ---------- Internal load balancer ----------

# One address, and one backend per API, so a VM leaves rotation only for the API that is not ready.
resource "google_compute_address" "api_internal" {
  name         = "${local.group_name}-internal"
  region       = var.region
  subnetwork   = google_compute_subnetwork.this.id
  address_type = "INTERNAL"
  purpose      = "SHARED_LOADBALANCER_VIP"
  address      = var.api_host_ip
}

resource "google_compute_region_health_check" "ready" {
  for_each            = local.api_ports
  name                = "${local.group_name}-${each.key}-ready"
  region              = var.region
  check_interval_sec  = 5
  timeout_sec         = 5
  healthy_threshold   = 2
  unhealthy_threshold = 3

  http_health_check {
    port         = tonumber(each.value)
    request_path = "/health/ready"
  }
}

resource "google_compute_region_backend_service" "api" {
  for_each                        = local.api_ports
  name                            = "${local.group_name}-${each.key}"
  region                          = var.region
  protocol                        = "TCP"
  load_balancing_scheme           = "INTERNAL"
  health_checks                   = [google_compute_region_health_check.ready[each.key].id]
  connection_draining_timeout_sec = 30

  backend {
    group          = google_compute_instance_group_manager.service.instance_group
    balancing_mode = "CONNECTION"
  }
}

resource "google_compute_forwarding_rule" "api" {
  for_each              = local.api_ports
  name                  = "${local.group_name}-${each.key}"
  region                = var.region
  load_balancing_scheme = "INTERNAL"
  ip_address            = google_compute_address.api_internal.id
  ip_protocol           = "TCP"
  ports                 = [each.value]
  subnetwork            = google_compute_subnetwork.this.id
  backend_service       = google_compute_region_backend_service.api[each.key].id
}

resource "google_compute_firewall" "health_checks" {
  name          = "${var.name_prefix}-allow-health-checks"
  network       = google_compute_network.this.id
  direction     = "INGRESS"
  source_ranges = local.health_check_ranges
  target_tags   = [local.network_tag]

  allow {
    protocol = "tcp"
    ports    = local.service_ports
  }
}

# ---------- Load driver ----------

# The load balancer keeps the client address, so the driver's tag must reach the service VMs.
resource "google_compute_firewall" "driver" {
  name        = "${var.name_prefix}-allow-driver"
  network     = google_compute_network.this.id
  direction   = "INGRESS"
  source_tags = [local.driver_tag]
  target_tags = [local.network_tag]

  allow {
    protocol = "tcp"
    ports    = local.service_ports
  }
}

# Runs tests/load/stepup.py with the Python already in the image. It has no service account and no
# external address. Terraform does not manage its power state: stop it between load tests.
resource "google_compute_instance" "driver" {
  name                      = "${var.name_prefix}-driver"
  machine_type              = var.driver_machine_type
  zone                      = var.zone
  tags                      = [local.driver_tag]
  allow_stopping_for_update = true

  boot_disk {
    initialize_params {
      image = "ubuntu-os-cloud/ubuntu-2404-lts-amd64"
      size  = 10
      type  = "pd-balanced"
    }
  }

  network_interface {
    subnetwork = google_compute_subnetwork.this.id
  }

  shielded_instance_config {
    enable_secure_boot          = true
    enable_vtpm                 = true
    enable_integrity_monitoring = true
  }

  metadata = {
    enable-oslogin = "TRUE"
  }
}
