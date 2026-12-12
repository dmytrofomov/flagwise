terraform {
  required_version = ">= 1.9"

  required_providers {
    google = {
      source  = "hashicorp/google"
      version = "~> 7.0"
    }
    random = {
      source  = "hashicorp/random"
      version = "~> 3.6"
    }
  }

  # Bucket comes from ../bootstrap: terraform init -backend-config=bucket=<state_bucket>
  backend "gcs" {
    prefix = "app"
  }
}

provider "google" {
  project = var.project_id
  region  = var.region
  zone    = var.zone
}
