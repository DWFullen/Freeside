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

variable "images" {
  description = "Image references by digest, set by the image build (PR 10) through the WEB_IMAGE, WORKER_IMAGE and TOR_IMAGE environment variables. Empty until the first build."
  type = object({
    web    = string
    worker = string
    tor    = string
  })
  default = { web = "", worker = "", tor = "" }
}

variable "secrets_ready" {
  description = "App Key Vault secret names whose values are set (variable APP_SECRETS_READY, a JSON list). Each is wired in only once listed."
  type        = set(string)
  default     = []
}

variable "operator_account_ids" {
  description = "PLACEHOLDER(operator-accounts): operator account IDs (variable OPERATOR_ACCOUNT_IDS_PROD, a JSON list)."
  type        = list(string)
  default     = []
}

variable "cloudflare_account_id" {
  description = "PLACEHOLDER(cloudflare-account-id): the Cloudflare account ID (variable CLOUDFLARE_ACCOUNT_ID). The API token comes from CLOUDFLARE_API_TOKEN, never a variable."
  type        = string
}

variable "disabled_rails" {
  description = "The rail kill switch (variable DISABLED_RAILS_PROD, a JSON list), for example [\"strike\"] during a Strike freeze."
  type        = list(string)
  default     = []
}

variable "btcpay_platform_store_id" {
  description = "PLACEHOLDER(btcpay-platform-store-id): the platform store's BTCPay ID (variable BTCPAY_PLATFORM_STORE_ID_<ENV>)."
  type        = string
  default     = ""
}

variable "email_domain_state" {
  description = "Stage of the custom email domain (variable EMAIL_DOMAIN_STATE_PROD): \"\", \"dns-set\" or \"verified\" (ADR 0017)."
  type        = string
  default     = ""
}
