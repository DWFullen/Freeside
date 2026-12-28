output "platform" {
  description = "Names and IDs from the platform module, for PR 8c and the app settings. Not secret."
  value = {
    key_vault_uri             = module.platform.key_vault_uri
    data_protection_key_uri   = module.platform.data_protection_key_uri
    receipt_signing_key_uri   = module.platform.receipt_signing_key_uri
    registry_login_server     = module.platform.registry_login_server
    postgres_fqdn             = module.platform.postgres_fqdn
    front_door_endpoint       = module.platform.front_door_endpoint_host
    custom_domain_txt         = module.platform.custom_domain_validation
    web_identity_client_id    = module.platform.app_identity_client_ids["web"]
    worker_identity_client_id = module.platform.app_identity_client_ids["worker"]
    email_dns_records         = module.platform.email_dns_records
    email_verification_states = module.platform.email_verification_states
    email_from                = module.platform.email_from
  }
}
