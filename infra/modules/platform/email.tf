# Transactional email (#17, ADR 0017): Azure Communication Services Email.
# The worker sends with its managed identity and a custom role that can send
# and nothing else (bootstrap's "Freeside Email Sender"), so there is no
# connection string, key or SMTP password anywhere. Local (key) auth is off on
# the Communication Services resource, and azapi never calls listKeys, so no
# key reaches state either.
#
# Every environment gets the free Azure-managed domain
# (DoNotReply@<guid>.azurecomm.net), which works on the first apply with no
# DNS. Its quota is small and can't be raised, so uat and prod also get a
# custom domain (settings.email_domain), brought up in three stages by
# email_domain_state:
#   ""         the domain exists; its DNS records are in the email_dns_records output
#   "dns-set"  the operator has added the records; Azure is asked to verify them
#   "verified" Azure shows every record Verified: link the domain and send from it

locals {
  email_custom = var.settings.email_domain != ""
  email_verify = local.email_custom && contains(["dns-set", "verified"], var.email_domain_state)
  email_live   = local.email_custom && var.email_domain_state == "verified"

  email_domains = merge(
    { managed = { name = "AzureManagedDomain", domain_management = "AzureManaged" } },
    local.email_custom ? { custom = { name = var.settings.email_domain, domain_management = "CustomerManaged" } } : {},
  )

  # What the worker sends from. A custom address only once the domain is linked.
  email_from = local.email_live ? "Freeside <no-reply@${var.settings.email_domain}>" : "DoNotReply@${module.email_service.domain_from_sender_domains["managed"]}"
}

module "email_service" {
  source           = "Azure/avm-res-communication-emailservice/azurerm"
  version          = "0.4.0"
  enable_telemetry = false

  name          = "ecs-${local.name}"
  location      = var.location
  parent_id     = local.rg_id
  data_location = "United States" # US-only sales (P5); data at rest stays in the US
  tags          = var.tags
  lock          = local.lock

  # Engagement tracking stays off on every domain (privacy.md): no open or
  # click tracking, and the adapter turns it off on each message too.
  email_communication_service_domains = local.email_domains

  # The From display name. Created only on a verified domain.
  email_communication_service_domain_sender_usernames = local.email_live ? {
    no_reply = {
      name                                        = "no-reply"
      email_communication_service_domain_name_key = "custom"
      display_name                                = "Freeside"
    }
  } : {}
}

# No AVM module for Communication Services. azapi rather than azurerm, whose
# resource exports the access keys into state (ADR 0012 rule 3).
resource "azapi_resource" "communication" {
  type      = "Microsoft.Communication/communicationServices@2025-05-01"
  name      = "acs-${local.name}-${local.suffix}"
  location  = "global"
  parent_id = local.rg_id

  body = {
    properties = {
      dataLocation     = "United States"
      disableLocalAuth = true # Entra only, like every other resource here (decision on #10)
      linkedDomains = concat(
        [module.email_service.domain_resource_ids["managed"]],
        local.email_live ? [module.email_service.domain_resource_ids["custom"]] : [],
      )
    }
  }

  response_export_values = ["properties.hostName"]
  tags                   = var.tags
}

# Asks Azure to check each record once the operator has added them. If DNS
# hadn't propagated yet, press Verify on the domain in the portal: that only
# re-checks DNS and changes no configuration.
resource "azapi_resource_action" "email_verify" {
  for_each = local.email_verify ? toset(["Domain", "SPF", "DKIM", "DKIM2"]) : toset([])

  type        = "Microsoft.Communication/emailServices/domains@2023-03-31"
  resource_id = module.email_service.domain_resource_ids["custom"]
  action      = "initiateVerification"
  method      = "POST"
  body        = { verificationType = each.key }
}
