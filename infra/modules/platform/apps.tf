# Container Apps (PR 8c, #37): a workload-profile environment with `web`
# and `worker`, each with a Tor client sidecar (ADR 0013). The apps are
# created once PR 10 has pushed images; until then only the environment
# exists.
module "container_env" {
  source           = "Azure/avm-res-app-managedenvironment/azurerm"
  version          = "0.6.0"
  enable_telemetry = false

  name                = "cae-${local.name}"
  resource_group_name = var.resource_group_name
  location            = var.location
  tags                = var.tags
  lock                = local.lock

  vnet_configuration = {
    infrastructure_subnet_id = module.vnet.subnets["apps"].resource_id
    # uat and prod: reachable only through Front Door Private Link.
    internal = var.settings.apps_internal
  }
  public_network_access = var.settings.apps_internal ? "Disabled" : "Enabled"
  zone_redundant        = var.settings.zone_redundant

  workload_profiles = [{
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }]

  # Logs go through Azure Monitor diagnostic settings, which work with the
  # workspace's shared keys turned off (decision on #10).
  app_logs_configuration = {
    destination = "azure-monitor"
  }
  diagnostic_settings = local.diagnostics
}

locals {
  apps_enabled = var.images.web != "" && var.images.worker != "" && var.images.tor != ""

  bitcoin_network = var.environment == "prod" ? "mainnet" : "signet"
  r2_ready        = contains(var.secrets_ready, "r2-access-key-id") && contains(var.secrets_ready, "r2-secret-access-key")

  # The platform's own BTCPay store (fallback revenue store) is configured only
  # with the node's URL and API key in place (docs/runbooks/btcpay-start9-setup.md).
  btcpay_store_ready = var.btcpay_platform_store_id != "" && contains(var.secrets_ready, "btcpay-base-url") && contains(var.secrets_ready, "btcpay-api-key")

  # Each app connects to Postgres as its own Entra principal, named after its
  # identity; the migration job (PR 10) creates those roles.
  common_settings = merge({
    ASPNETCORE_ENVIRONMENT                    = "Production"
    Bitcoin__Network                          = local.bitcoin_network
    Database__Authentication                  = "EntraManagedIdentity"
    DataProtection__KeyVaultKeyId             = azapi_resource.data_protection_key.output.properties.keyUri
    Btcpay__SocksProxy                        = "socks5://127.0.0.1:9050"
    Auth__PublicOrigin                        = "https://${var.settings.public_host}"
    Auth__Passkeys__ServerDomain              = var.settings.public_host
    Uploads__Adapter                          = "Azure"
    Uploads__Scanner                          = "Defender"
    Uploads__Azure__ServiceUri                = module.quarantine.resource.primary_blob_endpoint
    APPLICATIONINSIGHTS_AUTHENTICATION_STRING = "Authorization=AAD"
    },
    # R2 turns on only once both read-credential secrets exist; until then
    # downloads fail closed.
    { for k, v in { Artifacts__Adapter = "R2" } : k => v if local.r2_ready },
    { for k, v in { Btcpay__Stores__0__StoreId = var.btcpay_platform_store_id } : k => v if local.btcpay_store_ready },
    { for i, id in var.operator_account_ids : "Operators__AccountIds__${i}" => id },
  { for r in var.disabled_rails : "Payments__Rails__${r}__Disabled" => "true" }, var.app_settings)

  app_settings = {
    web = merge(local.common_settings, {
      Http__TrustForwardedHeaders = "true"
      Http__FrontDoorId           = module.front_door.resource.resource_guid
    })
    worker = merge(local.common_settings, {
      Receipts__Adapter                 = "KeyVault"
      Receipts__KeyVaultKeyId           = azapi_resource.receipt_signing_key.output.properties.keyUri
      Receipts__ManagedIdentityClientId = module.app_identity["worker"].client_id
      # Email through Azure Communication Services (email.tf, ADR 0017).
      Email__Adapter                      = "Acs"
      Email__Acs__Endpoint                = "https://${azapi_resource.communication.output.properties.hostName}/"
      Email__Acs__ManagedIdentityClientId = module.app_identity["worker"].client_id
      Email__From                         = local.email_from
    })
  }

  app_identity_settings = {
    for app in ["web", "worker"] : app => {
      AZURE_CLIENT_ID                         = module.app_identity[app].client_id
      Database__ManagedIdentityClientId       = module.app_identity[app].client_id
      DataProtection__ManagedIdentityClientId = module.app_identity[app].client_id
      Database__ConnectionString              = "Host=${module.postgres.fqdn};Database=freeside;Username=id-${local.name}-${app};SSL Mode=VerifyFull;GSS Encryption Mode=Disable"
    }
  }

  tor_sidecar = {
    name   = "tor"
    image  = var.images.tor
    cpu    = 0.25
    memory = "0.5Gi"
    # SOCKS5 on 127.0.0.1:9050 only (the image's torrc), so it is reachable
    # only from inside the replica. Guards on port 443 only, matching the NSG.
  }
}

module "app" {
  source           = "Azure/avm-res-app-containerapp/azurerm"
  version          = "0.10.0"
  enable_telemetry = false
  for_each         = local.apps_enabled ? toset(["web", "worker"]) : toset([])

  name                                  = "ca-${local.name}-${each.key}"
  resource_group_name                   = var.resource_group_name
  location                              = var.location
  container_app_environment_resource_id = module.container_env.resource_id
  workload_profile_name                 = "Consumption"
  revision_mode                         = "Single"
  tags                                  = var.tags

  managed_identities = {
    user_assigned_resource_ids = [module.app_identity[each.key].resource_id]
  }

  registries = [{
    server   = module.registry.login_server
    identity = module.app_identity[each.key].resource_id
  }]

  # Key Vault references by name only; values are never in Terraform.
  secrets = {
    for name, s in local.ready_secrets : name => {
      name                = name
      key_vault_secret_id = "${module.app_vault.uri}secrets/${name}"
      identity            = module.app_identity[each.key].resource_id
    } if contains(s.apps, each.key)
  }

  ingress = each.key == "web" ? {
    external_enabled           = true # inside the environment's network; internal environments have no public address
    target_port                = 8080
    transport                  = "http"
    allow_insecure_connections = false
    traffic_weight = [{
      latest_revision = true
      percentage      = 100
    }]
  } : null

  template = {
    min_replicas = each.key == "web" ? var.settings.web_min_replicas : 1
    max_replicas = each.key == "web" ? 5 : 2
    containers = [
      {
        name   = each.key
        image  = each.key == "web" ? var.images.web : var.images.worker
        cpu    = each.key == "web" ? 0.5 : 0.5
        memory = "1Gi"
        env = concat(
          [for k, v in merge(local.app_settings[each.key], local.app_identity_settings[each.key]) : { name = k, value = v }],
          [{ name = "APPLICATIONINSIGHTS_CONNECTION_STRING", value = module.app_insights.connection_string }],
          [for name, s in local.ready_secrets : { name = s.setting, secret_name = name } if contains(s.apps, each.key)],
        )
        liveness_probes = each.key == "web" ? [{
          transport = "HTTP"
          port      = 8080
          path      = "/healthz"
        }] : null
        readiness_probes = each.key == "web" ? [{
          transport = "HTTP"
          port      = 8080
          path      = "/healthz"
        }] : null
      },
      local.tor_sidecar,
    ]
  }

  depends_on = [azurerm_role_assignment.app, azurerm_role_assignment.app_secret]
}
