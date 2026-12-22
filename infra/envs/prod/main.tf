# prod environment. Differences between environments live in locals here,
# never in .tfvars (ADR 0012). Bitcoin network: mainnet (project.md §8.1).

provider "azurerm" {
  features {}
  subscription_id     = var.subscription_id
  tenant_id           = var.tenant_id
  storage_use_azuread = true
}

provider "azapi" {
  subscription_id = var.subscription_id
  tenant_id       = var.tenant_id
}

locals {
  environment = "prod"

  tags = {
    env           = local.environment
    owner         = "sprawl"
    "cost-center" = "freeside"
    "data-class"  = "confidential"
  }

  settings = {
    address_space         = "10.40.0.0/22"
    postgres_sku          = "GP_Standard_D2ds_v5"
    postgres_storage_mb   = 65536
    postgres_ha           = true
    postgres_backup_days  = 35
    postgres_geo_backup   = true
    log_retention_days    = 90
    log_daily_cap_gb      = 5
    monthly_budget_usd    = 600
    acr_sku               = "Premium"
    resource_lock_enabled = true
  }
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
}
