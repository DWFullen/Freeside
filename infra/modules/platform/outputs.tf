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

output "front_door_endpoint_host" {
  description = "Front Door endpoint host name; the custom domain's CNAME target."
  value       = module.front_door.frontdoor_endpoints["web"].host_name
}

output "custom_domain_validation" {
  description = "TXT record for the custom domain: name _dnsauth.<host>, this value. Null when no custom domain is used."
  value       = local.custom_domain ? module.front_door.frontdoor_custom_domains["public"].validation_token : null
}

output "front_door_id" {
  description = "Front Door profile ID (X-Azure-FDID), checked by the web app."
  value       = module.front_door.resource.resource_guid
}

output "app_identity_client_ids" {
  description = "Client IDs of the web and worker identities. Their names are the Postgres role names."
  value       = { for k, v in module.app_identity : k => v.client_id }
}

output "app_identity_principal_names" {
  description = "Names of the app identities, used as their Entra principals in Postgres."
  value       = { for k, v in module.app_identity : k => "id-${local.name}-${k}" }
}

output "migrate_job_name" {
  description = "The migrate job's name (az containerapp job start), or null before the first image build."
  value       = local.apps_enabled ? module.migrate_job["migrate"].container_app_job_name : null
}

output "restore_check_job_name" {
  description = "The restore drill's check job (#124), started by db-restore-drill.yml."
  value       = local.apps_enabled ? module.restore_check_job["restore-check"].container_app_job_name : null
}

output "drill_server_name" {
  description = "The fixed name of the drill's temporary restored server (#124). Not a secret."
  value       = local.drill_server_name
}

output "email_dns_records" {
  description = "DNS records for the custom email domain (ADR 0017): Domain (TXT), SPF (TXT), DKIM and DKIM2 (CNAME). Add them at the DNS host, then set EMAIL_DOMAIN_STATE_<ENV> to dns-set. Null without a custom domain."
  value       = local.email_custom ? module.email_service.domain_verification_records["custom"] : null
}

output "email_verification_states" {
  description = "Azure's verification status of each custom-domain record. Set EMAIL_DOMAIN_STATE_<ENV> to verified once all four show Verified."
  value       = local.email_custom ? module.email_service.domain_verification_states["custom"] : null
}

output "email_from" {
  description = "The address the worker sends from: the Azure-managed domain until the custom domain is verified."
  value       = local.email_from
}
