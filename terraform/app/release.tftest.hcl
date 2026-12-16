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
    condition = alltrue([
      for name, port in local.api_ports :
      one(yamldecode(local.compose).services[name].ports) == "${port}:8080" &&
      yamldecode(local.compose).services[name].depends_on["${name}-migrate"].condition == "service_completed_successfully" &&
      alltrue([
        for connection in [
          yamldecode(local.compose).services[name].environment.ConnectionStrings__Db,
          yamldecode(local.compose).services[name].environment.ConnectionStrings__Durability,
          yamldecode(local.compose).services["${name}-migrate"].environment.ConnectionStrings__Db
        ] : strcontains(connection, "Database=${name};Username=${name};Password=$${${upper(name)}_DB_PASSWORD}")
      ])
    ])
    error_message = "Each API must expose its own port, wait for its migration and use its own database credentials."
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
      toset(google_compute_firewall.iap_ssh_data.target_tags) == toset(["forum-reports-db", "forum-reports-mq", "forum-reports-driver"]) &&
      toset(one(google_compute_firewall.iap_ssh_data.allow).ports) == toset(["22"])
    )
    error_message = "Only the service VM reaches the data and broker ports; IAP reaches SSH only."
  }

  assert {
    condition     = toset(google_compute_firewall.iap.source_ranges) == toset(["35.235.240.0/20"])
    error_message = "Staging allows only IAP ingress."
  }
}

run "service_group" {
  command = plan

  # Direct connections per VM: four durability pools of 10 and four advisory locks. PgBouncer adds
  # 4 x 12 in each of two processes, and 30 stay free for migrations and administration (ADR 0008).
  assert {
    condition = (
      (var.max_replicas + google_compute_instance_group_manager.service.update_policy[0].max_surge_fixed) * 44 + 96 + 30
      <= tonumber(trimprefix(yamldecode(local.data_compose).services.postgres.command[2], "max_connections="))
    )
    error_message = "The largest group plus its rollout surge must fit PostgreSQL's connection budget."
  }

  assert {
    condition = alltrue([
      for name in keys(var.image_digests) :
      strcontains(yamldecode(local.compose).services[name].environment.ConnectionStrings__Durability, "Maximum Pool Size=10;")
    ])
    error_message = "The connection budget assumes durability pools of 10."
  }

  assert {
    condition = (
      google_compute_instance_group_manager.service.update_policy[0].max_unavailable_fixed == 0 &&
      google_compute_autoscaler.service.autoscaling_policy[0].min_replicas == 1 &&
      google_compute_autoscaler.service.autoscaling_policy[0].max_replicas == 2
    )
    error_message = "A rollout keeps capacity, and the group scales from one to two VMs."
  }

  assert {
    condition = alltrue([
      for name, port in local.api_ports :
      google_compute_forwarding_rule.api[name].load_balancing_scheme == "INTERNAL" &&
      tolist(google_compute_forwarding_rule.api[name].ports) == tolist([port]) &&
      google_compute_region_health_check.ready[name].http_health_check[0].port == tonumber(port) &&
      google_compute_region_health_check.ready[name].http_health_check[0].request_path == "/health/ready" &&
      contains(yamldecode(local.compose).services[name].ports, "${port}:8080")
    ])
    error_message = "Each API has an internal forwarding rule that follows its own readiness."
  }

  assert {
    condition = (
      toset(google_compute_firewall.health_checks.source_ranges) == toset(["35.191.0.0/16", "130.211.0.0/22"]) &&
      toset(google_compute_firewall.driver.source_tags) == toset(["forum-reports-driver"]) &&
      length(google_compute_instance.driver.network_interface[0].access_config) == 0
    )
    error_message = "Only health checkers and the load driver reach the APIs inside the network."
  }
}

run "too_many_replicas" {
  command = plan
  variables {
    max_replicas = 4
  }
  expect_failures = [var.max_replicas]
}

run "min_above_max" {
  command = plan
  variables {
    min_replicas = 3
    max_replicas = 2
  }
  expect_failures = [google_compute_autoscaler.service]
}

run "missing_manifest" {
  command = plan
  variables {
    image_digests = {}
  }
  expect_failures = [google_compute_instance_template.service]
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
