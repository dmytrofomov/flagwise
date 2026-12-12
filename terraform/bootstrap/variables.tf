variable "project_id" {
  description = "Google Cloud project to deploy into."
  type        = string
}

variable "region" {
  description = "Region for the state bucket."
  type        = string
  default     = "europe-central2"
}

variable "github_repository" {
  description = "GitHub repository allowed to deploy, as owner/name."
  type        = string

  validation {
    condition     = can(regex("^[^/]+/[^/]+$", var.github_repository))
    error_message = "Use the owner/name form, for example my-org/forum-reports."
  }
}

variable "deploy_branch" {
  description = "Only workflow runs on this branch can deploy."
  type        = string
  default     = "main"
}

variable "name_prefix" {
  description = "Prefix for every resource name; must match the app config."
  type        = string
  default     = "forum-reports"
}
