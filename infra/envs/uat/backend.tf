# Partial configuration: CI passes the rest with -backend-config from GitHub
# variables (tools/ci/tf-plan.sh). Static checks use -backend=false.
terraform {
  backend "azurerm" {
    use_azuread_auth = true
  }
}
