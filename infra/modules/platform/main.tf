# Azure core for one environment (Phase 0 PR 8b, #36): network, monitoring,
# the app Key Vault and its keys, the container registry, Postgres and the
# budget. Container Apps, Front Door and quarantine storage are PR 8c (#37).

data "azapi_resource" "rg" {
  type = "Microsoft.Resources/resourceGroups@2024-03-01"
  name = var.resource_group_name
}

# A short suffix for globally unique names. Not a secret.
resource "random_string" "suffix" {
  length  = 6
  special = false
  upper   = false
}

locals {
  rg_id  = data.azapi_resource.rg.id
  suffix = random_string.suffix.result
  name   = "freeside-${var.environment}"

  # /25 for the Container Apps environment (workload profiles need at least
  # /27; the headroom avoids recreating the environment to grow it), /27 for
  # private endpoints. The rest of the space is left free.
  subnets = {
    apps      = cidrsubnet(var.settings.address_space, 3, 0)
    endpoints = cidrsubnet(var.settings.address_space, 5, 4)
  }

  diagnostics = {
    to_workspace = {
      name                  = "to-log-analytics"
      workspace_resource_id = module.log_analytics.resource_id
    }
  }

  lock = var.settings.resource_lock_enabled ? { kind = "CanNotDelete" } : null
}
