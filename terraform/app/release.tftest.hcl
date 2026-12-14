mock_provider "google" {}
mock_provider "random" {}

variables {
  project_id = "flagwise-test"
  image_digests = {
    for name in ["accounts", "posts", "reports", "moderation"] : name => "sha256:${sha256(name)}"
  }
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

run "partial_manifest" {
  command = plan
  variables {
    image_digests = { accounts = "sha256:${sha256("accounts")}" }
  }
  expect_failures = [var.image_digests]
}
