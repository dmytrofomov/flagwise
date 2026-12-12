terraform {
  required_version = ">= 1.9"

  required_providers {
    google = {
      source  = "hashicorp/google"
      version = "~> 7.0"
    }
  }
  # Local state on purpose: this config creates the bucket that holds the app config's state.
  # Keep terraform.tfstate out of git (see .gitignore); it holds no secrets.
}

provider "google" {
  project = var.project_id
  region  = var.region
}
