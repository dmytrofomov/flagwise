output "vm_name" {
  value = google_compute_instance.this.name
}

output "data_vm_name" {
  description = "Data VM with PostgreSQL and PgBouncer (ADR 0010)."
  value       = google_compute_instance.data.name
}

output "broker_vm_name" {
  description = "Broker VM with RabbitMQ (ADR 0010)."
  value       = google_compute_instance.broker.name
}

output "data_reset_command" {
  description = "Purges every broker queue, then empties every staging database, while the services keep running."
  value = join(" && ", [
    "gcloud compute ssh ${google_compute_instance.broker.name} --zone ${var.zone} --project ${var.project_id} --tunnel-through-iap --command 'sudo POSTGRES= COMPOSE=\"docker compose -f /opt/forum-reports-mq/docker-compose.yml --env-file /opt/forum-reports-mq/.env\" sh /opt/forum-reports-mq/reset-data.sh'",
    "gcloud compute ssh ${google_compute_instance.data.name} --zone ${var.zone} --project ${var.project_id} --tunnel-through-iap --command 'sudo RABBITMQ= COMPOSE=\"docker compose -f /opt/forum-reports-db/docker-compose.yml --env-file /opt/forum-reports-db/.env\" sh /opt/forum-reports-db/reset-data.sh'",
  ])
}

output "registry" {
  description = "Push images as <registry>/<service>:<tag>, service in lower case."
  value       = local.registry
}

output "image_digests" {
  description = "Desired revisions. Verify against running containers after apply."
  value       = var.image_digests
}

output "pgbouncer_digest" {
  description = "Desired PgBouncer revision."
  value       = var.pgbouncer_digest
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
