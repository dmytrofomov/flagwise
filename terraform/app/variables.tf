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

variable "image_digests" {
  description = "Immutable service revisions. Only registry bootstrap can omit the manifest."
  type        = map(string)
  default     = {}
  nullable    = false

  validation {
    condition = length(var.image_digests) == 0 || (
      toset(keys(var.image_digests)) == toset(["accounts", "posts", "reports", "moderation"]) &&
      alltrue([for digest in values(var.image_digests) : can(regex("^sha256:[0-9a-f]{64}$", digest))])
    )
    error_message = "Supply exactly one sha256 digest per API."
  }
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
