# Quarantine for developer uploads (#104-#108): Entra only, grants are
# user-delegation SAS, Defender scans every upload before the worker
# promotes it to R2. Public endpoint, because developers' browsers upload
# straight to it (infra/README.md, deviations).
module "quarantine" {
  source           = "Azure/avm-res-storage-storageaccount/azurerm"
  version          = "0.11.2"
  enable_telemetry = false

  name      = "stfsq${var.environment}${local.suffix}"
  location  = var.location
  parent_id = local.rg_id
  tags      = var.tags

  account_replication_type          = "ZRS"
  account_sku_name                  = "Standard_ZRS"
  shared_access_key_enabled         = false
  default_to_oauth_authentication   = true
  infrastructure_encryption_enabled = true
  allow_nested_items_to_be_public   = false
  cross_tenant_replication_enabled  = false
  min_tls_version                   = "TLS1_2"
  public_network_access_enabled     = true
  network_rules                     = null

  blob_properties = {
    versioning_enabled                = false
    delete_retention_policy           = { enabled = true, days = 7 }
    container_delete_retention_policy = { enabled = true, days = 7 }
    cors_rules = [{
      allowed_origins    = ["https://${var.settings.public_host}"]
      allowed_methods    = ["PUT", "OPTIONS"]
      allowed_headers    = ["content-type", "content-length", "x-ms-blob-type", "x-ms-version", "x-ms-date", "x-ms-client-request-id", "x-ms-blob-content-type"]
      exposed_headers    = ["etag", "x-ms-request-id"]
      max_age_in_seconds = 3600
    }]
  }

  containers = {
    quarantine = { name = "quarantine" }
  }

  diagnostic_settings_blob = local.diagnostics
}

locals {
  quarantine_container_id = "${module.quarantine.resource_id}/blobServices/default/containers/quarantine"
}

# No AVM module: none is published for Defender for Storage settings.
resource "azapi_resource" "quarantine_defender" {
  type      = "Microsoft.Security/defenderForStorageSettings@2022-12-01-preview"
  name      = "current"
  parent_id = module.quarantine.resource_id

  # Malware scanning on upload; results land as blob index tags, which the
  # worker reads (fails closed without a verdict). The cap bounds the cost.
  body = {
    properties = {
      isEnabled = true
      malwareScanning = {
        onUpload = {
          isEnabled     = true
          capGBPerMonth = var.settings.quarantine_scan_cap_gb
        }
      }
      sensitiveDataDiscovery            = { isEnabled = false }
      overrideSubscriptionLevelSettings = true
    }
  }
}
