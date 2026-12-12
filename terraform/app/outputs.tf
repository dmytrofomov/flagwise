output "vm_name" {
  value = google_compute_instance.this.name
}

output "external_ip" {
  description = "Services answer here on 5101-5104 only from allowed_source_ranges."
  value       = google_compute_address.this.address
}

output "registry" {
  description = "Push images as <registry>/<service>:<tag>, service in lower case."
  value       = local.registry
}

output "image_tag" {
  description = "Tag currently deployed; pass it back as -var image_tag=... for a local plan."
  value       = var.image_tag
}

output "redeploy_command" {
  description = "Re-runs the start-up script so the VM pulls the images named in its metadata."
  value       = "gcloud compute ssh ${google_compute_instance.this.name} --zone ${var.zone} --project ${var.project_id} --tunnel-through-iap --command 'sudo google_metadata_script_runner startup'"
}

output "iap_tunnel_commands" {
  description = "Run one command per terminal to forward API ports 5101-5104 for the local demo."
  value = [
    for port in local.service_ports :
    "gcloud compute start-iap-tunnel ${google_compute_instance.this.name} ${port} --local-host-port=localhost:${port} --zone ${var.zone} --project ${var.project_id}"
  ]
}
