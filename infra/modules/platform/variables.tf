variable "environment" {
  description = "dev, uat or prod."
  type        = string

  validation {
    condition     = contains(["dev", "uat", "prod"], var.environment)
    error_message = "environment must be dev, uat or prod."
  }
}

variable "location" {
  description = "Azure region (decision on #12)."
  type        = string
}

variable "tenant_id" {
  description = "Entra tenant ID, for Postgres Entra authentication."
  type        = string
}

variable "resource_group_name" {
  description = "The environment's resource group, created by infra/bootstrap."
  type        = string
}

variable "operator_group_object_id" {
  description = "PLACEHOLDER(operator-entra-group): object ID of the Entra group of operators. Postgres Entra administrator."
  type        = string

  validation {
    condition     = can(regex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", var.operator_group_object_id))
    error_message = "operator_group_object_id must be an Entra object ID (set the OPERATOR_ENTRA_GROUP_ID GitHub variable)."
  }
}

variable "operator_group_name" {
  description = "Display name of the operator group, which Postgres uses as the administrator's role name."
  type        = string
}

variable "operator_ip_ranges" {
  description = "Public IP ranges (CIDR) allowed through the app Key Vault firewall so an operator can set secret values. Empty except while an operator is doing that."
  type        = list(string)
  default     = []
}

variable "settings" {
  description = "Per-environment sizing, set in each environment root's locals."
  type = object({
    address_space         = string
    postgres_sku          = string
    postgres_storage_mb   = number
    postgres_ha           = bool
    postgres_backup_days  = number
    postgres_geo_backup   = bool
    log_retention_days    = number
    log_daily_cap_gb      = number
    monthly_budget_usd    = number
    acr_sku               = string
    resource_lock_enabled = bool
  })
}

variable "tags" {
  description = "Tags on every resource: env, owner, cost-center, data-class."
  type        = map(string)
}
