terraform {
  required_version = "= 1.16.4"

  required_providers {
    azurerm = {
      source  = "hashicorp/azurerm"
      version = "= 4.81.0"
    }
    azapi = {
      source  = "Azure/azapi"
      version = "= 2.12.0"
    }
    modtm = {
      source  = "Azure/modtm"
      version = "= 0.4.0"
    }
    random = {
      source  = "hashicorp/random"
      version = "= 3.9.1"
    }
    cloudflare = {
      source  = "cloudflare/cloudflare"
      version = "= 5.26.0"
    }
    time = {
      source  = "hashicorp/time"
      version = "= 0.14.2"
    }
  }
}
