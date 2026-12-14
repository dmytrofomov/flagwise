mock_provider "google" {}
mock_provider "random" {}

variables {
  project_id = "flagwise-test"
  image_digests = {
    for name in ["accounts", "posts", "reports", "moderation"] : name => "sha256:${sha256(name)}"
  }
  pgbouncer_digest = "sha256:${sha256("pgbouncer")}"
}

run "staging" {
  command = plan

  assert {
    condition = alltrue([
      for name, digest in var.image_digests :
      yamldecode(local.compose).services[name].image == "${local.registry}/${name}@${digest}" &&
      yamldecode(local.compose).services["${name}-migrate"].image == "${local.registry}/${name}@${digest}"
    ])
    error_message = "The API and its migration job must use the promoted revision."
  }

  assert {
    condition = alltrue([
      for name in keys(var.image_digests) :
      startswith(yamldecode(local.compose).services[name].environment.ConnectionStrings__Db, "Host=10.10.0.10;Port=6432;") &&
      startswith(yamldecode(local.compose).services[name].environment.ConnectionStrings__Durability, "Host=10.10.0.10;Port=5432;") &&
      startswith(yamldecode(local.compose).services["${name}-migrate"].environment.ConnectionStrings__Db, "Host=10.10.0.10;Port=5432;") &&
      yamldecode(local.compose).services[name].environment.RabbitMq__Host == "10.10.0.11"
    ])
    error_message = "EF goes through PgBouncer on the data VM; Wolverine storage and migrations connect directly; RabbitMQ is on the broker VM (ADR 0008, 0010)."
  }

  assert {
    condition     = length(setintersection(keys(yamldecode(local.compose).services), ["postgres", "pgbouncer", "rabbitmq"])) == 0
    error_message = "The service VM runs no data containers (ADR 0010)."
  }

  assert {
    condition = (
      yamldecode(local.data_compose).services.pgbouncer.image == "${local.registry}/pgbouncer@${var.pgbouncer_digest}" &&
      toset(keys(yamldecode(local.data_compose).services)) == toset(["postgres", "pgbouncer"])
    )
    error_message = "The data VM runs PostgreSQL and the promoted PgBouncer."
  }

  assert {
    condition = (
      toset(keys(yamldecode(local.broker_compose).services)) == toset(["rabbitmq"]) &&
      yamldecode(local.broker_compose).services.rabbitmq.environment.RABBITMQ_DEFAULT_PASS == "$${RABBITMQ_PASSWORD}"
    )
    error_message = "The broker VM runs only RabbitMQ, with its password left for compose to fill."
  }

  assert {
    condition = (
      google_compute_instance.data.network_interface[0].network_ip == "10.10.0.10" &&
      google_compute_instance.broker.network_interface[0].network_ip == "10.10.0.11" &&
      toset(google_compute_firewall.data.source_tags) == toset(["forum-reports"]) &&
      toset(google_compute_firewall.data.target_tags) == toset(["forum-reports-db"]) &&
      toset(one(google_compute_firewall.data.allow).ports) == toset(["5432", "6432"]) &&
      toset(google_compute_firewall.broker.source_tags) == toset(["forum-reports"]) &&
      toset(google_compute_firewall.broker.target_tags) == toset(["forum-reports-mq"]) &&
      toset(one(google_compute_firewall.broker.allow).ports) == toset(["5672"]) &&
      toset(google_compute_firewall.iap_ssh_data.target_tags) == toset(["forum-reports-db", "forum-reports-mq"]) &&
      toset(one(google_compute_firewall.iap_ssh_data.allow).ports) == toset(["22"])
    )
    error_message = "Only the service VM reaches the data and broker ports; IAP reaches SSH only."
  }

  assert {
    condition     = toset(google_compute_firewall.iap.source_ranges) == toset(["35.235.240.0/20"])
    error_message = "Staging allows only IAP ingress."
  }
}

run "missing_manifest" {
  command = plan
  variables {
    image_digests = {}
  }
  expect_failures = [google_compute_instance.this]
}

run "missing_pgbouncer" {
  command = plan
  variables {
    pgbouncer_digest = ""
  }
  expect_failures = [google_compute_instance.data]
}

run "data_host_outside_subnet" {
  command = plan
  variables {
    data_host_ip = "10.20.0.10"
  }
  expect_failures = [var.data_host_ip]
}

run "broker_host_outside_subnet" {
  command = plan
  variables {
    broker_host_ip = "10.20.0.11"
  }
  expect_failures = [var.broker_host_ip]
}

run "partial_manifest" {
  command = plan
  variables {
    image_digests = { accounts = "sha256:${sha256("accounts")}" }
  }
  expect_failures = [var.image_digests]
}
