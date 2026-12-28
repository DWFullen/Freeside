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
    address_space          = string
    postgres_sku           = string
    postgres_storage_mb    = number
    postgres_ha            = bool
    postgres_backup_days   = number
    postgres_geo_backup    = bool
    log_retention_days     = number
    log_daily_cap_gb       = number
    monthly_budget_usd     = number
    acr_sku                = string
    resource_lock_enabled  = bool
    front_door_premium     = bool
    apps_internal          = bool
    zone_redundant         = bool
    web_min_replicas       = number
    public_host            = string
    quarantine_scan_cap_gb = number
    email_domain           = string # custom sending domain (ADR 0017); "" = the Azure-managed domain only
  })
}

variable "email_domain_state" {
  description = "Stage of the custom email domain (email.tf, ADR 0017): \"\" until its DNS records are added, \"dns-set\" to have Azure verify them, \"verified\" once every record shows Verified. From the GitHub variable EMAIL_DOMAIN_STATE_<ENV>. Not secret."
  type        = string
  default     = ""

  validation {
    condition     = contains(["", "dns-set", "verified"], var.email_domain_state)
    error_message = "email_domain_state must be \"\", \"dns-set\" or \"verified\"."
  }
}

variable "tags" {
  description = "Tags on every resource: env, owner, cost-center, data-class."
  type        = map(string)
}

variable "images" {
  description = "Container images by digest (repository@sha256:...), from PR 10's build. Empty until the first build is pushed: the apps and Front Door origin are created only once web and tor are set."
  type = object({
    web    = string
    worker = string
    tor    = string
  })
  default = { web = "", worker = "", tor = "" }

  validation {
    condition     = alltrue([for v in values(var.images) : v == "" || can(regex("@sha256:[0-9a-f]{64}$", v))])
    error_message = "Images must be pinned by digest (…@sha256:<64 hex>)."
  }
}

variable "secrets_ready" {
  description = "Key Vault secret names whose values an operator has set. Each one is wired into the apps that use it, with a read grant on that secret alone. A secret is never referenced before it exists."
  type        = set(string)
  default     = []
}

variable "app_settings" {
  description = "Plain (non-secret) settings for both apps, as configuration keys with __ separators."
  type        = map(string)
  default     = {}
}

variable "operator_account_ids" {
  description = "PLACEHOLDER(operator-accounts): Freeside account IDs of operators (#80). Config only, never the database."
  type        = list(string)
  default     = []
}

variable "disabled_rails" {
  description = "Rails turned off by the kill switch (Payments:Rails:<id>:Disabled, payments.md §8.3), for example during a Strike freeze. Not secret."
  type        = list(string)
  default     = []

  validation {
    condition     = alltrue([for r in var.disabled_rails : contains(["strike", "btcpay-onchain", "lnurl-verify"], r)])
    error_message = "disabled_rails may only name strike, btcpay-onchain or lnurl-verify."
  }
}

variable "btcpay_platform_store_id" {
  description = "PLACEHOLDER(btcpay-platform-store-id): the platform store's ID on the environment's BTCPay. Not a secret. Empty until the node exists."
  type        = string
  default     = ""

  validation {
    condition     = can(regex("^[A-Za-z0-9]{0,64}$", var.btcpay_platform_store_id))
    error_message = "A BTCPay store ID is letters and digits only."
  }
}
