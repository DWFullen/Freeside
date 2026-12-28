# One user-assigned identity per app, plus the migrator that runs the migrate
# job (migrations.tf) and is a Postgres Entra administrator. Grants are as narrow as Azure allows:
# a role on one secret, one key, one container, never a whole vault or
# account (ADR 0012; the apply identity can only grant the roles bootstrap
# allows).
module "app_identity" {
  source           = "Azure/avm-res-managedidentity-userassignedidentity/azurerm"
  version          = "0.6.0"
  enable_telemetry = false
  for_each         = toset(["web", "worker", "migrator"])

  name                = "id-${local.name}-${each.key}"
  resource_group_name = var.resource_group_name
  location            = var.location
  tags                = var.tags
}

locals {
  # Key Vault secret name => configuration key and the apps that read it.
  # Names come from docs/plans/placeholders.md. Strike and ACH secrets are
  # added with their adapters.
  app_secrets = {
    "btcpay-base-url"                = { setting = "Btcpay__BaseUrl", apps = ["web", "worker"] }
    "btcpay-api-key"                 = { setting = "Btcpay__ApiKey", apps = ["web", "worker"] }
    "btcpay-webhook-secret-platform" = { setting = "Btcpay__Stores__0__WebhookSecret", apps = ["web", "worker"] }
    "btcpay-provisioning-key"        = { setting = "Btcpay__ProvisioningApiKey", apps = ["worker"] }        # the web host refuses it (P4)
    "email-smtp-password"            = { setting = "Email__Smtp__Password", apps = ["worker"] }             # only for an SMTP relay; Azure uses ACS with managed identity (ADR 0017)
    "r2-access-key-id"               = { setting = "Artifacts__R2__AccessKeyId", apps = ["web", "worker"] } # read-only token
    "r2-secret-access-key"           = { setting = "Artifacts__R2__SecretAccessKey", apps = ["web", "worker"] }
    "r2-write-access-key-id"         = { setting = "Artifacts__R2__WriteAccessKeyId", apps = ["worker"] }
    "r2-write-secret-access-key"     = { setting = "Artifacts__R2__WriteSecretAccessKey", apps = ["worker"] }
  }

  # The platform store's webhook secret needs its store ID beside it, or the
  # app's options check refuses to start (Btcpay:Stores:0:StoreId).
  ready_secrets = {
    for name, s in local.app_secrets : name => s
    if contains(var.secrets_ready, name) && (name != "btcpay-webhook-secret-platform" || local.btcpay_store_ready)
  }

  secret_grants = merge([
    for name, s in local.ready_secrets : {
      for app in s.apps : "${app}/${name}" => { app = app, secret = name }
    }
  ]...)

  role_grants = {
    "web/acr-pull"            = { app = "web", scope = module.registry.resource_id, role = "AcrPull" }
    "worker/acr-pull"         = { app = "worker", scope = module.registry.resource_id, role = "AcrPull" }
    "migrator/acr-pull"       = { app = "migrator", scope = module.registry.resource_id, role = "AcrPull" }
    "web/data-protection"     = { app = "web", scope = azapi_resource.data_protection_key.id, role = "Key Vault Crypto User" }
    "worker/data-protection"  = { app = "worker", scope = azapi_resource.data_protection_key.id, role = "Key Vault Crypto User" }
    "worker/receipt-signing"  = { app = "worker", scope = azapi_resource.receipt_signing_key.id, role = "Key Vault Crypto User" } # only the worker signs receipts
    "web/app-insights"        = { app = "web", scope = module.app_insights.resource_id, role = "Monitoring Metrics Publisher" }
    "worker/app-insights"     = { app = "worker", scope = module.app_insights.resource_id, role = "Monitoring Metrics Publisher" }
    "web/quarantine-write"    = { app = "web", scope = local.quarantine_container_id, role = "Storage Blob Data Contributor" }
    "web/quarantine-delegate" = { app = "web", scope = module.quarantine.resource_id, role = "Storage Blob Delegator" }
    "worker/quarantine-tags"  = { app = "worker", scope = local.quarantine_container_id, role = "Storage Blob Data Owner" } # Defender's verdict is a blob index tag
    "worker/email-send"       = { app = "worker", scope = azapi_resource.communication.id, role = "Freeside Email Sender" } # custom role from bootstrap: send only, no keys (ADR 0017)
  }
}

# No AVM module: role assignments on single resources owned by other modules.
resource "azurerm_role_assignment" "app" {
  for_each = local.role_grants

  scope                = each.value.scope
  role_definition_name = each.value.role
  principal_id         = module.app_identity[each.value.app].principal_id
  principal_type       = "ServicePrincipal"
}

# No AVM module: a role on one Key Vault secret.
resource "azurerm_role_assignment" "app_secret" {
  for_each = local.secret_grants

  scope                = "${module.app_vault.resource_id}/secrets/${each.value.secret}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = module.app_identity[each.value.app].principal_id
  principal_type       = "ServicePrincipal"
}
