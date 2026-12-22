# All passed as TF_VAR_* from GitHub secrets and variables
# (.github/workflows/terraform-env.yml). None is committed.

variable "tenant_id" {
  description = "PLACEHOLDER(azure-tenant-subscriptions): the Entra tenant ID (secret AZURE_TENANT_ID)."
  type        = string
}

variable "subscription_id" {
  description = "PLACEHOLDER(azure-tenant-subscriptions): the subscription (secret AZURE_SUBSCRIPTION_ID)."
  type        = string
}

variable "operator_group_object_id" {
  description = "PLACEHOLDER(operator-entra-group): object ID of the Entra operator group (variable OPERATOR_ENTRA_GROUP_ID)."
  type        = string
}

variable "operator_ip_ranges" {
  description = "Operator IP ranges allowed through the app Key Vault firewall while setting secrets (variable OPERATOR_IP_RANGES, a JSON list). Normally empty."
  type        = list(string)
  default     = []
}
