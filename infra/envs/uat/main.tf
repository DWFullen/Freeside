# uat environment. Differences between environments live in locals here,
# never in .tfvars (ADR 0012). Bitcoin network: signet (project.md §8.1).

provider "azurerm" {
  features {}
  subscription_id     = var.subscription_id
  tenant_id           = var.tenant_id
  storage_use_azuread = true
}

# The token reaches the provider only as CLOUDFLARE_API_TOKEN, read by CI
# from the ops Key Vault (ADR 0012 rule 1).
provider "cloudflare" {}

provider "azapi" {
  subscription_id = var.subscription_id
  tenant_id       = var.tenant_id
}

locals {
  environment = "uat"

  tags = {
    env           = local.environment
    owner         = "sprawl"
    "cost-center" = "freeside"
    "data-class"  = "test"
  }

  settings = {
    address_space          = "10.30.0.0/22"
    postgres_sku           = "B_Standard_B2s"
    postgres_storage_mb    = 32768
    postgres_ha            = false
    postgres_backup_days   = 7
    postgres_geo_backup    = false
    log_retention_days     = 30
    log_daily_cap_gb       = 2
    monthly_budget_usd     = 300
    acr_sku                = "Standard"
    front_door_premium     = true
    apps_internal          = true
    zone_redundant         = false
    web_min_replicas       = 0
    public_host            = "uat.freesidegames.com"
    quarantine_scan_cap_gb = 200
    email_domain           = "mail.uat.freesidegames.com"
    resource_lock_enabled  = false
  }
}

module "artifacts" {
  source = "../../modules/artifacts"

  environment           = local.environment
  cloudflare_account_id = var.cloudflare_account_id
  public_host           = local.settings.public_host
  lock_indefinitely     = local.environment == "prod"
}

module "platform" {
  source = "../../modules/platform"

  environment              = local.environment
  location                 = "eastus2"
  tenant_id                = var.tenant_id
  resource_group_name      = "rg-freeside-${local.environment}"
  operator_group_object_id = var.operator_group_object_id
  operator_group_name      = "freeside-operators"
  operator_ip_ranges       = var.operator_ip_ranges
  settings                 = local.settings
  tags                     = local.tags
  images                   = var.images
  secrets_ready            = var.secrets_ready
  operator_account_ids     = var.operator_account_ids
  btcpay_platform_store_id = var.btcpay_platform_store_id
  disabled_rails           = var.disabled_rails
  email_domain_state       = var.email_domain_state
  app_settings = {
    Artifacts__R2__Endpoint = module.artifacts.s3_endpoint
    Artifacts__R2__Bucket   = module.artifacts.bucket
  }
}
