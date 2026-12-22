# Front Door and WAF (Phase 0 R6). dev: Standard, custom WAF rules, public
# origin guarded by the app's X-Azure-FDID check. uat and prod: Premium,
# managed DRS and Bot Manager rules, Private Link to the internal Container
# Apps environment.
locals {
  front_door_sku = var.settings.front_door_premium ? "Premium_AzureFrontDoor" : "Standard_AzureFrontDoor"
  web_fqdn       = local.apps_enabled ? trimprefix(module.app["web"].fqdn_url, "https://") : ""
  custom_domain  = !endswith(var.settings.public_host, ".azurefd.net")

  waf_custom_rules = {
    rate_limit = {
      name                           = "RateLimitPerClientIp"
      enabled                        = true
      priority                       = 100
      type                           = "RateLimitRule"
      action                         = "Block"
      rate_limit_duration_in_minutes = 1
      rate_limit_threshold           = 600
      match_conditions = {
        all = {
          match_variable     = "RequestUri"
          operator           = "RegEx"
          negation_condition = false
          match_values       = [".*"]
        }
      }
    }
    methods = {
      name     = "AllowedMethodsOnly"
      enabled  = true
      priority = 110
      type     = "MatchRule"
      action   = "Block"
      match_conditions = {
        method = {
          match_variable     = "RequestMethod"
          operator           = "Equal"
          negation_condition = true
          match_values       = ["GET", "HEAD", "POST", "OPTIONS"]
        }
      }
    }
  }

  waf_managed_rules = var.settings.front_door_premium ? {
    drs = {
      type    = "Microsoft_DefaultRuleSet"
      version = "2.1"
      action  = "Block"
    }
    bots = {
      type    = "Microsoft_BotManagerRuleSet"
      version = "1.1"
      action  = "Block"
    }
  } : {}
}

module "front_door" {
  source           = "Azure/avm-res-cdn-profile/azurerm"
  version          = "0.3.1"
  enable_telemetry = false

  name                     = "afd-${local.name}"
  resource_group_name      = var.resource_group_name
  location                 = "global"
  sku                      = local.front_door_sku
  response_timeout_seconds = 60
  tags                     = var.tags

  front_door_endpoints = {
    web = { name = "fde-${local.name}-${local.suffix}" }
  }

  front_door_custom_domains = local.custom_domain ? {
    public = {
      name      = replace(var.settings.public_host, ".", "-")
      host_name = var.settings.public_host
      tls = {
        certificate_type    = "ManagedCertificate"
        minimum_tls_version = "TLS12"
      }
    }
  } : {}

  front_door_origin_groups = local.apps_enabled ? {
    web = {
      name = "web"
      health_probe = {
        probe = {
          interval_in_seconds = 60
          path                = "/healthz"
          protocol            = "Https"
          request_type        = "GET"
        }
      }
      load_balancing = {
        lb = {
          additional_latency_in_milliseconds = 0
          sample_size                        = 4
          successful_samples_required        = 3
        }
      }
    }
  } : {}

  front_door_origins = local.apps_enabled ? {
    web = {
      name                           = "web"
      origin_group_key               = "web"
      host_name                      = local.web_fqdn
      host_header                    = local.web_fqdn
      certificate_name_check_enabled = true
      private_link = var.settings.front_door_premium ? {
        environment = {
          request_message        = "Freeside ${var.environment} Front Door"
          target_type            = "managedEnvironments"
          location               = var.location
          private_link_target_id = module.container_env.resource_id
        }
      } : {}
    }
  } : {}

  front_door_routes = local.apps_enabled ? {
    web = {
      name                   = "web"
      endpoint_key           = "web"
      origin_group_key       = "web"
      origin_keys            = ["web"]
      forwarding_protocol    = "HttpsOnly"
      https_redirect_enabled = true
      supported_protocols    = ["Http", "Https"]
      patterns_to_match      = ["/*"]
      link_to_default_domain = true
      custom_domain_keys     = local.custom_domain ? ["public"] : []
    }
  } : {}

  front_door_firewall_policies = {
    waf = {
      name                              = "waf${var.environment}${local.suffix}"
      resource_group_name               = var.resource_group_name
      sku_name                          = local.front_door_sku
      enabled                           = true
      mode                              = "Prevention"
      custom_block_response_status_code = 403
      custom_rules                      = local.waf_custom_rules
      managed_rules                     = local.waf_managed_rules
    }
  }

  front_door_security_policies = {
    waf = {
      name = "waf"
      firewall = {
        front_door_firewall_policy_key = "waf"
        association = {
          endpoint_keys     = ["web"]
          domain_keys       = local.custom_domain ? ["public"] : []
          patterns_to_match = ["/*"]
        }
      }
    }
  }

  # Downloads go through R2, not Front Door (ADR 0004), so page egress should
  # stay small. Alert on a day well above normal (decision on #16).
  metric_alerts = {
    egress = {
      name        = "afd-${local.name}-egress"
      description = "Front Door sent more than expected to clients in 24 hours."
      frequency   = "PT1H"
      window_size = "P1D"
      severity    = 2
      criterias = [{
        metric_namespace = "Microsoft.Cdn/profiles"
        metric_name      = "ResponseSize"
        aggregation      = "Total"
        operator         = "GreaterThan"
        threshold        = (var.environment == "prod" ? 100 : 20) * 1024 * 1024 * 1024
      }]
      actions = [{ action_group_id = module.action_group.resource_id }]
    }
  }

  diagnostic_settings = local.diagnostics
}
