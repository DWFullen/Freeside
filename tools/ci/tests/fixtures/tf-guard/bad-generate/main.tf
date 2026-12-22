module "vm" {
  source                             = "Azure/avm-res-compute-virtualmachine/azurerm"
  version                            = "0.19.0"
  enable_telemetry                   = false
  generate_admin_password_or_ssh_key = true
}
