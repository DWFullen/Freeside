# Not secret, but kept out of the repository: set them as GitHub variables (README.md).

output "tfstate_storage_account" {
  description = "State storage account, for the TFSTATE_STORAGE_ACCOUNT variable."
  value       = module.tfstate.name
}

output "tfstate_resource_group" {
  description = "State resource group, for the TFSTATE_RESOURCE_GROUP variable."
  value       = module.tfstate_rg.name
}

output "ops_key_vault" {
  description = "Ops Key Vault holding CI-only secrets, for the OPS_KEY_VAULT variable."
  value       = module.ops_vault.name
}

output "identities" {
  description = "Client IDs for the AZURE_CLIENT_ID_<ENV>_<PLAN|APPLY|PUSH> variables."
  value       = { for k, v in module.identity : k => v.client_id }
}
