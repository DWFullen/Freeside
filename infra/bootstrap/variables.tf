variable "tenant_id" {
  description = "PLACEHOLDER(azure-tenant-subscriptions): the Entra tenant ID. Pass with TF_VAR_tenant_id; never committed."
  type        = string
}

variable "subscription_id" {
  description = "PLACEHOLDER(azure-tenant-subscriptions): the one subscription that holds every environment (decision on #12). Pass with TF_VAR_subscription_id."
  type        = string
}

variable "ops_secrets_ready" {
  description = "Set true once the operator has created the ops Key Vault secrets (Cloudflare tokens). Role assignments on a secret need the secret to exist."
  type        = bool
  default     = false
}
