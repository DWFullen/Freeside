# The migrate job (#40): the worker image's `migrate` command, run by hand
# (`az containerapp job start`) after each image deploy and before the new
# revision takes traffic. It creates the web and worker identities' Postgres
# roles, puts them in freeside_app, and applies EF Core migrations
# (Freeside.Infrastructure/Database/DatabaseMigrator.cs). It holds no secrets
# and needs no Tor sidecar.
module "migrate_job" {
  source           = "Azure/avm-res-app-job/azurerm"
  version          = "0.3.0"
  enable_telemetry = false
  for_each         = local.apps_enabled ? toset(["migrate"]) : toset([])

  name                                  = "caj-${local.name}-migrate"
  resource_group_name                   = var.resource_group_name
  location                              = var.location
  container_app_environment_resource_id = module.container_env.resource_id
  workload_profile_name                 = "Consumption"
  replica_timeout_in_seconds            = 1800
  replica_retry_limit                   = 0
  tags                                  = var.tags

  managed_identities = {
    user_assigned_resource_ids = [module.app_identity["migrator"].resource_id]
  }

  registries = [{
    server   = module.registry.login_server
    identity = module.app_identity["migrator"].resource_id
  }]

  trigger_config = {
    manual_trigger_config = {
      parallelism              = 1
      replica_completion_count = 1
    }
  }

  template = {
    container = {
      name   = "migrate"
      image  = var.images.worker
      cpu    = 0.5
      memory = "1Gi"
      args   = ["migrate"]
      env = [for k, v in {
        DOTNET_ENVIRONMENT                = "Production"
        Bitcoin__Network                  = local.bitcoin_network
        Database__Authentication          = "EntraManagedIdentity"
        Database__ConnectionString        = "Host=${module.postgres.fqdn};Database=freeside;Username=id-${local.name}-migrator;SSL Mode=VerifyFull;GSS Encryption Mode=Disable"
        Database__ManagedIdentityClientId = module.app_identity["migrator"].client_id
        AZURE_CLIENT_ID                   = module.app_identity["migrator"].client_id
        Migrations__AppPrincipals__0      = "id-${local.name}-web"
        Migrations__AppPrincipals__1      = "id-${local.name}-worker"
      } : { name = k, value = v }]
    }
  }

  depends_on = [azurerm_role_assignment.app]
}

# The restore drill's check (#124): the worker image's `check-restore` command,
# started by .github/workflows/db-restore-drill.yml after it restores the
# database to a temporary server with this fixed name. It compares the live
# database with the restored copy at the restore point (counts and a ledger
# hash, never rows) and fails if they differ. Same identity as the migrate job,
# which is an Entra administrator on the source and, as a restore copies the
# server's administrators, on the restored copy (Hypothesis: confirm on the
# first drill).
locals {
  drill_server_name = "psql-${local.name}-${local.suffix}-drill"
}

module "restore_check_job" {
  source           = "Azure/avm-res-app-job/azurerm"
  version          = "0.3.0"
  enable_telemetry = false
  for_each         = local.apps_enabled ? toset(["restore-check"]) : toset([])

  name                                  = "caj-${local.name}-restore-check"
  resource_group_name                   = var.resource_group_name
  location                              = var.location
  container_app_environment_resource_id = module.container_env.resource_id
  workload_profile_name                 = "Consumption"
  replica_timeout_in_seconds            = 1800
  replica_retry_limit                   = 0
  tags                                  = var.tags

  managed_identities = {
    user_assigned_resource_ids = [module.app_identity["migrator"].resource_id]
  }

  registries = [{
    server   = module.registry.login_server
    identity = module.app_identity["migrator"].resource_id
  }]

  trigger_config = {
    manual_trigger_config = {
      parallelism              = 1
      replica_completion_count = 1
    }
  }

  template = {
    container = {
      name   = "restore-check"
      image  = var.images.worker
      cpu    = 0.5
      memory = "1Gi"
      args   = ["check-restore"]
      env = [for k, v in {
        DOTNET_ENVIRONMENT                = "Production"
        Bitcoin__Network                  = local.bitcoin_network
        Database__Authentication          = "EntraManagedIdentity"
        Database__ConnectionString        = "Host=${module.postgres.fqdn};Database=freeside;Username=id-${local.name}-migrator;SSL Mode=VerifyFull;GSS Encryption Mode=Disable"
        Database__ManagedIdentityClientId = module.app_identity["migrator"].client_id
        AZURE_CLIENT_ID                   = module.app_identity["migrator"].client_id
        RestoreCheck__RestoredHost        = "${local.drill_server_name}.postgres.database.azure.com"
      } : { name = k, value = v }]
    }
  }

  depends_on = [azurerm_role_assignment.app]
}
