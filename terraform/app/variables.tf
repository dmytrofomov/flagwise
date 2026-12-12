variable "project_id" {
  description = "Google Cloud project; the same one ../bootstrap was applied to."
  type        = string
}

variable "region" {
  description = "Region for the registry, network and VM."
  type        = string
  default     = "europe-central2"
}

variable "zone" {
  description = "Zone for the VM and its data disk."
  type        = string
  default     = "europe-central2-a"
}

variable "name_prefix" {
  description = "Prefix for every resource name; must match ../bootstrap."
  type        = string
  default     = "forum-reports"
}

variable "image_tag" {
  description = "Tag of the four service images in Artifact Registry. CI passes the commit SHA."
  type        = string
}

variable "machine_type" {
  description = "Compute Engine machine type for the six-container stack. Validate memory usage under load."
  type        = string
  default     = "e2-medium"
}

variable "data_disk_size_gb" {
  description = "Persistent disk for the PostgreSQL and RabbitMQ data. It outlives the VM."
  type        = number
  default     = 10
}

variable "allowed_source_ranges" {
  description = <<-EOT
    CIDR ranges that may reach the service ports 5101-5104 directly. Empty by default:
    the services trust the X-User-Id and X-Role headers, so open them only to addresses you control.
    Without it, reach them through an IAP tunnel (see the iap_tunnel_commands output).
  EOT
  type        = list(string)
  default     = []
}

variable "moderation_base_url" {
  description = "Optional model endpoint including /v1. Leave empty to run the offline rules."
  type        = string
  default     = ""
}

variable "moderation_model" {
  description = "Model name for the moderation assessor. Use a dated snapshot."
  type        = string
  default     = ""
}

variable "moderation_timeout_seconds" {
  type    = number
  default = 15
}
