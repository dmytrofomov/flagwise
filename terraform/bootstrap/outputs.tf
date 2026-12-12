output "state_bucket" {
  description = "GitHub variable TF_STATE_BUCKET, and -backend-config=bucket=... for ../app."
  value       = google_storage_bucket.tfstate.name
}

output "deployer_service_account" {
  description = "GitHub variable GCP_DEPLOYER_SA."
  value       = google_service_account.deployer.email
}

output "workload_identity_provider" {
  description = "GitHub variable GCP_WIF_PROVIDER."
  value       = google_iam_workload_identity_pool_provider.github.name
}

output "vm_service_account" {
  description = "Identity the VM runs as; ../app looks it up by name."
  value       = google_service_account.vm.email
}
