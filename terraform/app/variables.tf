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

variable "pgbouncer_digest" {
  description = "Immutable revision of the PgBouncer image built from docker/pgbouncer (ADR 0008)."
  type        = string
  default     = ""
  nullable    = false

  validation {
    condition     = var.pgbouncer_digest == "" || can(regex("^sha256:[0-9a-f]{64}$", var.pgbouncer_digest))
    error_message = "Supply a sha256 digest."
  }
}

variable "machine_type" {
  description = "Machine type for each service VM, which runs the four APIs. Shared-core types throttle below full CPU, which hides load from the autoscaler."
  type        = string
  default     = "t2d-standard-2"
}

variable "min_replicas" {
  description = "Fewest service VMs. Set it equal to max_replicas for a fixed-size capacity test."
  type        = number
  default     = 1

  validation {
    condition     = var.min_replicas >= 1 && floor(var.min_replicas) == var.min_replicas
    error_message = "Use a whole number of at least 1."
  }
}

variable "max_replicas" {
  description = "Most service VMs. Two fit the project's 12 vCPU quota; PostgreSQL's connection budget allows three plus one during a rollout (ADR 0008)."
  type        = number
  default     = 2

  validation {
    condition     = var.max_replicas >= 1 && var.max_replicas <= 3 && floor(var.max_replicas) == var.max_replicas
    error_message = "Use 1 to 3. Raise max_connections and recompute the ADR 0008 budget before allowing more."
  }
}

variable "cpu_target" {
  description = "Average service VM CPU the autoscaler aims for."
  type        = number
  default     = 0.6

  validation {
    condition     = var.cpu_target >= 0.3 && var.cpu_target <= 0.9
    error_message = "Use 0.3 to 0.9."
  }
}

variable "api_host_ip" {
  description = "Static internal address of the API load balancer inside the 10.10.0.0/24 subnet."
  type        = string
  default     = "10.10.0.20"

  validation {
    condition     = can(regex("^10\\.10\\.0\\.([2-9]|[1-9][0-9]|1[0-9][0-9]|2[0-4][0-9]|25[0-3])$", var.api_host_ip))
    error_message = "Use a host address inside 10.10.0.0/24, from .2 to .253."
  }
}

variable "driver_machine_type" {
  description = "Machine type for the load driver VM."
  type        = string
  default     = "e2-standard-2"
}

variable "data_machine_type" {
  description = "Machine type for the data VM: PostgreSQL and PgBouncer (ADR 0010). Shared-core types throttle under sustained load."
  type        = string
  default     = "t2d-standard-4"
}

variable "data_boot_disk_gb" {
  description = "Boot disk of the data VM. It holds the disposable databases and goes with the VM."
  type        = number
  default     = 20
}

variable "data_host_ip" {
  description = "Static internal address of the data VM inside the 10.10.0.0/24 subnet."
  type        = string
  default     = "10.10.0.10"

  validation {
    condition     = can(cidrhost("10.10.0.0/24", 0)) && can(regex("^10\\.10\\.0\\.([2-9]|[1-9][0-9]|1[0-9][0-9]|2[0-4][0-9]|25[0-3])$", var.data_host_ip))
    error_message = "Use a host address inside 10.10.0.0/24, from .2 to .253."
  }
}

variable "broker_machine_type" {
  description = "Machine type for the broker VM, which runs RabbitMQ (ADR 0010)."
  type        = string
  default     = "e2-standard-2"
}

variable "broker_host_ip" {
  description = "Static internal address of the broker VM inside the 10.10.0.0/24 subnet."
  type        = string
  default     = "10.10.0.11"

  validation {
    condition     = can(regex("^10\\.10\\.0\\.([2-9]|[1-9][0-9]|1[0-9][0-9]|2[0-4][0-9]|25[0-3])$", var.broker_host_ip))
    error_message = "Use a host address inside 10.10.0.0/24, from .2 to .253."
  }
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
