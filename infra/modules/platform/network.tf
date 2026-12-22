module "vnet" {
  source           = "Azure/avm-res-network-virtualnetwork/azurerm"
  version          = "0.23.0"
  enable_telemetry = false

  name          = "vnet-${local.name}"
  parent_id     = local.rg_id
  location      = var.location
  address_space = [var.settings.address_space]
  tags          = var.tags

  subnets = {
    apps = {
      name             = "snet-apps"
      address_prefixes = [local.subnets.apps]
      network_security_group = {
        id = module.nsg_apps.resource_id
      }
      delegations = [{
        name = "container-apps"
        service_delegation = {
          name = "Microsoft.App/environments"
        }
      }]
    }
    endpoints = {
      name             = "snet-endpoints"
      address_prefixes = [local.subnets.endpoints]
      network_security_group = {
        id = module.nsg_endpoints.resource_id
      }
      private_endpoint_network_policies = "Enabled"
    }
  }
}

# Deny by default. The apps subnet takes traffic from Front Door and the
# Azure load balancer only, and reaches out only on 443 (Strike, relays,
# NIP-05 hosts, R2, Tor guards on 443; ADR 0013) and 587 (mail submission).
module "nsg_apps" {
  source           = "Azure/avm-res-network-networksecuritygroup/azurerm"
  version          = "0.7.0"
  enable_telemetry = false

  name      = "nsg-${local.name}-apps"
  parent_id = local.rg_id
  location  = var.location
  tags      = var.tags

  security_rules = {
    in_front_door = {
      name                       = "allow-in-front-door"
      priority                   = 100
      direction                  = "Inbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_address_prefix      = "AzureFrontDoor.Backend"
      source_port_range          = "*"
      destination_address_prefix = local.subnets.apps
      destination_port_ranges    = ["443"]
    }
    in_load_balancer = {
      name                       = "allow-in-azure-load-balancer"
      priority                   = 110
      direction                  = "Inbound"
      access                     = "Allow"
      protocol                   = "*"
      source_address_prefix      = "AzureLoadBalancer"
      source_port_range          = "*"
      destination_address_prefix = local.subnets.apps
      destination_port_range     = "*"
    }
    in_same_subnet = {
      name                       = "allow-in-apps-subnet"
      priority                   = 120
      direction                  = "Inbound"
      access                     = "Allow"
      protocol                   = "*"
      source_address_prefix      = local.subnets.apps
      source_port_range          = "*"
      destination_address_prefix = local.subnets.apps
      destination_port_range     = "*"
    }
    in_deny = {
      name                       = "deny-in-all"
      priority                   = 4096
      direction                  = "Inbound"
      access                     = "Deny"
      protocol                   = "*"
      source_address_prefix      = "*"
      source_port_range          = "*"
      destination_address_prefix = "*"
      destination_port_range     = "*"
    }
    out_same_subnet = {
      name                       = "allow-out-apps-subnet"
      priority                   = 100
      direction                  = "Outbound"
      access                     = "Allow"
      protocol                   = "*"
      source_address_prefix      = local.subnets.apps
      source_port_range          = "*"
      destination_address_prefix = local.subnets.apps
      destination_port_range     = "*"
    }
    out_endpoints = {
      name                       = "allow-out-private-endpoints"
      priority                   = 110
      direction                  = "Outbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_address_prefix      = local.subnets.apps
      source_port_range          = "*"
      destination_address_prefix = local.subnets.endpoints
      destination_port_ranges    = ["443", "5432"]
    }
    out_azure = {
      name                       = "allow-out-azure-platform"
      priority                   = 120
      direction                  = "Outbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_address_prefix      = local.subnets.apps
      source_port_range          = "*"
      destination_address_prefix = "AzureCloud"
      destination_port_ranges    = ["443"]
    }
    out_internet = {
      name                       = "allow-out-internet-https-smtp"
      priority                   = 130
      direction                  = "Outbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_address_prefix      = local.subnets.apps
      source_port_range          = "*"
      destination_address_prefix = "Internet"
      destination_port_ranges    = ["443", "587"]
    }
    out_deny = {
      name                       = "deny-out-all"
      priority                   = 4096
      direction                  = "Outbound"
      access                     = "Deny"
      protocol                   = "*"
      source_address_prefix      = "*"
      source_port_range          = "*"
      destination_address_prefix = "*"
      destination_port_range     = "*"
    }
  }
}

# Private endpoints take connections from the apps subnet only.
module "nsg_endpoints" {
  source           = "Azure/avm-res-network-networksecuritygroup/azurerm"
  version          = "0.7.0"
  enable_telemetry = false

  name      = "nsg-${local.name}-endpoints"
  parent_id = local.rg_id
  location  = var.location
  tags      = var.tags

  security_rules = {
    in_apps = {
      name                       = "allow-in-apps"
      priority                   = 100
      direction                  = "Inbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_address_prefix      = local.subnets.apps
      source_port_range          = "*"
      destination_address_prefix = local.subnets.endpoints
      destination_port_ranges    = ["443", "5432"]
    }
    in_deny = {
      name                       = "deny-in-all"
      priority                   = 4096
      direction                  = "Inbound"
      access                     = "Deny"
      protocol                   = "*"
      source_address_prefix      = "*"
      source_port_range          = "*"
      destination_address_prefix = "*"
      destination_port_range     = "*"
    }
    out_deny = {
      name                       = "deny-out-all"
      priority                   = 4096
      direction                  = "Outbound"
      access                     = "Deny"
      protocol                   = "*"
      source_address_prefix      = "*"
      source_port_range          = "*"
      destination_address_prefix = "*"
      destination_port_range     = "*"
    }
  }
}

locals {
  private_dns_zones = {
    key_vault = "privatelink.vaultcore.azure.net"
    postgres  = "privatelink.postgres.database.azure.com"
    blob      = "privatelink.blob.core.windows.net"
  }
}

module "private_dns" {
  source           = "Azure/avm-res-network-privatednszone/azurerm"
  version          = "0.6.0"
  enable_telemetry = false
  for_each         = local.private_dns_zones

  domain_name = each.value
  parent_id   = local.rg_id
  tags        = var.tags

  virtual_network_links = {
    vnet = {
      name               = "link-${local.name}"
      virtual_network_id = module.vnet.resource_id
    }
  }
}
