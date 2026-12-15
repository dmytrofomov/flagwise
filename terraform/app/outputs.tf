output "service_group_name" {
  description = "Managed instance group with the service VMs (ADR 0011)."
  value       = google_compute_instance_group_manager.service.name
}

output "api_host" {
  description = "Internal load balancer address for ports 5101-5104, reachable from the load driver VM."
  value       = google_compute_address.api_internal.address
}

output "driver_vm_name" {
  description = "Load driver VM. Stop it between load tests."
  value       = google_compute_instance.driver.name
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

output "list_service_vms_command" {
  description = "Lists the current service VMs. Their names change whenever the group replaces a VM."
  value       = "gcloud compute instance-groups managed list-instances ${google_compute_instance_group_manager.service.name} --zone ${var.zone} --project ${var.project_id}"
}

output "redeploy_command" {
  description = "Replaces every service VM on the current release, one at a time."
  value       = "gcloud compute instance-groups managed rolling-action replace ${google_compute_instance_group_manager.service.name} --max-surge 1 --max-unavailable 0 --zone ${var.zone} --project ${var.project_id}"
}

output "iap_tunnel_commands" {
  description = "Run one command per terminal to forward API ports 5101-5104 for the local demo. Replace SERVICE_VM with a name from list_service_vms_command."
  value = [
    for port in local.service_ports :
    "gcloud compute start-iap-tunnel SERVICE_VM ${port} --local-host-port=localhost:${port} --zone ${var.zone} --project ${var.project_id}"
  ]
}
