# The app Key Vault (ADR 0012 rule 6): RBAC, purge protection, private
# endpoint. Premium, because the receipt key is an HSM key (ADR 0015).
# Secret values are never set by Terraform; an operator sets them by name
# (docs/plans/placeholders.md).
module "app_vault" {
  source           = "Azure/avm-res-keyvault-vault/azurerm"
  version          = "0.13.2"
  enable_telemetry = false

  name                          = "kv-${local.name}-${local.suffix}"
  parent_id                     = local.rg_id
  location                      = var.location
  tenant_id                     = var.tenant_id
  sku_name                      = "premium"
  purge_protection_enabled      = true
  soft_delete_retention_days    = 90
  public_network_access_enabled = true
  tags                          = var.tags
  lock                          = local.lock

  # Closed except for operator IP ranges while an operator sets secret values
  # (infra/README.md, deviations). The app uses the private endpoint.
  network_acls = {
    bypass         = "None"
    default_action = "Deny"
    ip_rules       = var.operator_ip_ranges
  }

  private_endpoints = {
    vault = {
      name                          = "pe-kv-${local.name}"
      subnet_resource_id            = module.vnet.subnets["endpoints"].resource_id
      private_dns_zone_resource_ids = [module.private_dns["key_vault"].resource_id]
      tags                          = var.tags
    }
  }

  diagnostic_settings = local.diagnostics
}

# Keys are created through Azure Resource Manager, not the Key Vault data
# plane, so CI runners need no network path to the vault. Key material never
# leaves the HSM and is never in state.

# No AVM module: the AVM vault module creates keys through the data plane,
# which the CI runners can't reach behind the vault firewall.
resource "azapi_resource" "data_protection_key" {
  type      = "Microsoft.KeyVault/vaults/keys@2024-11-01"
  name      = "data-protection"
  parent_id = module.app_vault.resource_id

  # Wraps the ASP.NET Core Data Protection key ring stored in Postgres
  # (DataProtection:KeyVaultKeyId).
  body = {
    properties = {
      kty     = "RSA-HSM"
      keySize = 3072
      keyOps  = ["wrapKey", "unwrapKey"]
      attributes = {
        enabled    = true
        exportable = false
      }
      rotationPolicy = {
        attributes = { expiryTime = "P2Y" }
        lifetimeActions = [
          { action = { type = "rotate" }, trigger = { timeAfterCreate = "P1Y" } },
          { action = { type = "notify" }, trigger = { timeBeforeExpiry = "P30D" } },
        ]
      }
    }
  }

  response_export_values = ["properties.keyUri"]
  tags                   = var.tags

  lifecycle {
    prevent_destroy = true
  }
}

# No AVM module: same reason as the data protection key.
resource "azapi_resource" "receipt_signing_key" {
  type      = "Microsoft.KeyVault/vaults/keys@2024-11-01"
  name      = "receipt-signing"
  parent_id = module.app_vault.resource_id

  # Signs buyer receipts, ES256 (ADR 0015, Receipts:KeyVaultKeyId). Not
  # rotated automatically: the public key is published in the JWK Set, and
  # old receipts must stay verifiable.
  body = {
    properties = {
      kty       = "EC-HSM"
      curveName = "P-256"
      keyOps    = ["sign", "verify"]
      attributes = {
        enabled    = true
        exportable = false
      }
    }
  }

  response_export_values = ["properties.keyUri"]
  tags                   = var.tags

  lifecycle {
    prevent_destroy = true
  }
}
