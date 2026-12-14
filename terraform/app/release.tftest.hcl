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
      startswith(yamldecode(local.compose).services[name].environment.ConnectionStrings__Db, "Host=pgbouncer;Port=6432;") &&
      startswith(yamldecode(local.compose).services[name].environment.ConnectionStrings__Durability, "Host=postgres;") &&
      startswith(yamldecode(local.compose).services["${name}-migrate"].environment.ConnectionStrings__Db, "Host=postgres;")
    ])
    error_message = "EF goes through PgBouncer; Wolverine storage and migrations connect directly (ADR 0008)."
  }

  assert {
    condition     = yamldecode(local.compose).services.pgbouncer.image == "${local.registry}/pgbouncer@${var.pgbouncer_digest}"
    error_message = "PgBouncer must run the promoted revision."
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
  expect_failures = [google_compute_instance.this]
}

run "partial_manifest" {
  command = plan
  variables {
    image_digests = { accounts = "sha256:${sha256("accounts")}" }
  }
  expect_failures = [var.image_digests]
}
