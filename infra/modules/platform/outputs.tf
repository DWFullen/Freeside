# Inputs for PR 8c (#37) and the app settings. None of these is a secret.

output "subnet_ids" {
  description = "Subnet resource IDs: apps (Container Apps) and endpoints (private endpoints)."
  value       = { for k, v in module.vnet.subnets : k => v.resource_id }
}

output "private_dns_zone_ids" {
  description = "Private DNS zone resource IDs by purpose."
  value       = { for k, v in module.private_dns : k => v.resource_id }
}

output "log_analytics_workspace_id" {
  description = "Log Analytics workspace resource ID, for diagnostic settings."
  value       = module.log_analytics.resource_id
}

output "app_insights_connection_string" {
  description = "App Insights connection string. Local auth is off, so it only names the endpoint; ingestion needs Entra (Monitoring Metrics Publisher)."
  value       = module.app_insights.connection_string
  sensitive   = true
}

output "app_insights_id" {
  description = "App Insights resource ID, for the Monitoring Metrics Publisher role."
  value       = module.app_insights.resource_id
}

output "action_group_id" {
  description = "Action group that alerts the subscription owners."
  value       = module.action_group.resource_id
}

output "key_vault_id" {
  description = "App Key Vault resource ID."
  value       = module.app_vault.resource_id
}

output "key_vault_uri" {
  description = "App Key Vault URI, for Key Vault secret references."
  value       = module.app_vault.uri
}

output "data_protection_key_uri" {
  description = "DataProtection:KeyVaultKeyId (versionless)."
  value       = azapi_resource.data_protection_key.output.properties.keyUri
}

output "data_protection_key_id" {
  description = "Resource ID of the data protection key, for scoping Key Vault Crypto User."
  value       = azapi_resource.data_protection_key.id
}

output "receipt_signing_key_uri" {
  description = "Receipts:KeyVaultKeyId (versionless)."
  value       = azapi_resource.receipt_signing_key.output.properties.keyUri
}

output "receipt_signing_key_id" {
  description = "Resource ID of the receipt signing key, for scoping Key Vault Crypto User."
  value       = azapi_resource.receipt_signing_key.id
}

output "registry_id" {
  description = "Container registry resource ID."
  value       = module.registry.resource_id
}

output "registry_login_server" {
  description = "Container registry login server."
  value       = module.registry.login_server
}

output "postgres_fqdn" {
  description = "Postgres server FQDN (resolves to the private endpoint inside the VNet)."
  value       = module.postgres.fqdn
}

output "postgres_id" {
  description = "Postgres server resource ID."
  value       = module.postgres.resource_id
}
