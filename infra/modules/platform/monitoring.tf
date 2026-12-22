# Local (shared-key) authentication is off on both, so the keys the providers
# read back into state can't be used (decision on #10, ADR 0012 rule 4).
module "log_analytics" {
  source           = "Azure/avm-res-operationalinsights-workspace/azurerm"
  version          = "0.8.0"
  enable_telemetry = false

  name      = "log-${local.name}"
  parent_id = local.rg_id
  location  = var.location
  tags      = var.tags

  log_analytics_workspace_sku                           = "PerGB2018"
  log_analytics_workspace_retention_in_days             = var.settings.log_retention_days
  log_analytics_workspace_daily_quota_gb                = var.settings.log_daily_cap_gb
  log_analytics_workspace_local_authentication_enabled  = false
  log_analytics_workspace_shared_keys_retrieval_enabled = false
  # No Azure Monitor Private Link Scope (infra/README.md, deviations). Data
  # comes from diagnostic settings and Entra-authenticated App Insights.
  log_analytics_workspace_internet_ingestion_enabled = "true"
  log_analytics_workspace_internet_query_enabled     = "true"
}

module "app_insights" {
  source           = "Azure/avm-res-insights-component/azurerm"
  version          = "0.5.0"
  enable_telemetry = false

  name                          = "appi-${local.name}"
  parent_id                     = local.rg_id
  location                      = var.location
  workspace_id                  = module.log_analytics.resource_id
  application_type              = "web"
  local_authentication_disabled = true
  retention_in_days             = var.settings.log_retention_days
  daily_data_cap_in_gb          = var.settings.log_daily_cap_gb
  tags                          = var.tags
}

# Alerts go to whoever holds Owner on the subscription (inherited on the
# resource group), so no email address is written down anywhere.
module "action_group" {
  source           = "Azure/avm-res-insights-actiongroup/azurerm"
  version          = "0.3.0"
  enable_telemetry = false

  name       = "ag-${local.name}-operators"
  short_name = "fs-${var.environment}"
  parent_id  = local.rg_id
  location   = "global"
  tags       = var.tags

  arm_role_receivers = {
    owners = {
      name                    = "subscription-owners"
      role_id                 = "8e3af657-a8ff-443c-a75c-2fe8c4bcb635" # Owner
      use_common_alert_schema = true
    }
  }
}

# App logs keep less than the workspace (#122). They are redacted, but are
# still the place a buyer's activity could be pieced together from, so they
# go after 30 days in every environment (AGENTS.md invariant 10). Metrics
# and Azure diagnostics keep the workspace's retention (90 days in prod).
locals {
  app_log_retention_days = min(30, var.settings.log_retention_days)
}

resource "azurerm_log_analytics_workspace_table" "app_console_logs" {
  for_each = toset(["ContainerAppConsoleLogs", "ContainerAppSystemLogs"])

  workspace_id            = module.log_analytics.resource_id
  name                    = each.key
  retention_in_days       = local.app_log_retention_days
  total_retention_in_days = local.app_log_retention_days
}
