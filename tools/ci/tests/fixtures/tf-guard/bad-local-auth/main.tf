module "law" {
  source           = "Azure/avm-res-operationalinsights-workspace/azurerm"
  version          = "0.8.0"
  enable_telemetry = false
}
