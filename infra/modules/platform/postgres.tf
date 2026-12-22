# Postgres Flexible Server: Entra ID only, private endpoint, point-in-time
# restore. Two Entra administrators: the operator group, and the migrator
# identity, which the migrate job (migrations.tf) uses to create the app
# identities' roles and apply migrations. The apps themselves are never admins.
module "postgres" {
  source           = "Azure/avm-res-dbforpostgresql-flexibleserver/azurerm"
  version          = "0.3.0"
  enable_telemetry = false

  name                = "psql-${local.name}-${local.suffix}"
  resource_group_name = var.resource_group_name
  location            = var.location
  server_version      = "18"
  sku_name            = var.settings.postgres_sku
  storage_mb          = var.settings.postgres_storage_mb
  auto_grow_enabled   = true
  zone                = "1"
  tags                = var.tags
  lock                = local.lock

  authentication = {
    active_directory_auth_enabled = true
    password_auth_enabled         = false
    tenant_id                     = var.tenant_id
  }
  ad_administrator = {
    operators = {
      tenant_id      = var.tenant_id
      object_id      = var.operator_group_object_id
      principal_name = var.operator_group_name
      principal_type = "Group"
    }
    migrator = {
      tenant_id      = var.tenant_id
      object_id      = module.app_identity["migrator"].principal_id
      principal_name = "id-${local.name}-migrator"
      principal_type = "ServicePrincipal"
    }
  }

  backup_retention_days         = var.settings.postgres_backup_days
  geo_redundant_backup_enabled  = var.settings.postgres_geo_backup
  high_availability             = var.settings.postgres_ha ? { mode = "ZoneRedundant" } : null
  public_network_access_enabled = false
  # The module's default is an allow-all rule (0.0.0.0-255.255.255.255).
  firewall_rules = {}

  maintenance_window = {
    day_of_week  = 0
    start_hour   = 8 # 03:00 US Eastern
    start_minute = 0
  }

  server_configuration = {
    require_secure_transport = { name = "require_secure_transport", config = "on" }
    ssl_min_protocol_version = { name = "ssl_min_protocol_version", config = "TLSv1.3" }
    log_connections          = { name = "log_connections", config = "on" }
    log_disconnections       = { name = "log_disconnections", config = "on" }
  }

  databases = {
    freeside = { name = "freeside" }
  }

  private_endpoints = {
    postgres = {
      name                          = "pe-psql-${local.name}"
      subnet_resource_id            = module.vnet.subnets["endpoints"].resource_id
      subresource_name              = "postgresqlServer"
      private_dns_zone_resource_ids = [module.private_dns["postgres"].resource_id]
      tags                          = var.tags
    }
  }

  diagnostic_settings = local.diagnostics
}
