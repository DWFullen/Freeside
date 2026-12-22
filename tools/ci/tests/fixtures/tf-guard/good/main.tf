terraform {
  required_version = "= 1.16.4"
}
module "rg" {
  source           = "Azure/avm-res-resources-resourcegroup/azurerm"
  version          = "0.5.0"
  enable_telemetry = false
  tags = {
    a = "b"
  }
}
resource "random_string" "suffix" {
  length = 6
}
