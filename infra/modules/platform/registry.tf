# Container registry: admin user and anonymous pull off, Entra only.
module "registry" {
  source           = "Azure/avm-res-containerregistry-registry/azurerm"
  version          = "0.9.0"
  enable_telemetry = false

  name                    = "acrfreeside${var.environment}${local.suffix}"
  resource_group_name     = var.resource_group_name
  location                = var.location
  sku                     = var.settings.acr_sku
  admin_enabled           = false
  anonymous_pull_enabled  = false
  export_policy_enabled   = var.settings.acr_sku == "Premium" ? false : true
  zone_redundancy_enabled = var.settings.acr_sku == "Premium"
  data_endpoint_enabled   = var.settings.acr_sku == "Premium"
  # Public endpoint: GitHub-hosted runners push images (infra/README.md).
  public_network_access_enabled = true
  role_assignment_mode          = "AbacRepositoryPermissions"
  tags                          = var.tags

  diagnostic_settings = local.diagnostics
}
