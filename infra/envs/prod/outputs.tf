output "platform" {
  description = "Names and IDs from the platform module, for PR 8c and the app settings. Not secret."
  value = {
    key_vault_uri           = module.platform.key_vault_uri
    data_protection_key_uri = module.platform.data_protection_key_uri
    receipt_signing_key_uri = module.platform.receipt_signing_key_uri
    registry_login_server   = module.platform.registry_login_server
    postgres_fqdn           = module.platform.postgres_fqdn
  }
}
