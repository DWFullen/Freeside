# Bootstrap (#35; ADR 0012). Run once, locally, by the subscription Owner, then migrate this
# state into the backend it creates (README.md). Everything here is AVM, with telemetry off.

provider "azurerm" {
  features {}
  subscription_id     = var.subscription_id
  tenant_id           = var.tenant_id
  storage_use_azuread = true
}

provider "azapi" {
  subscription_id = var.subscription_id
  tenant_id       = var.tenant_id
}

locals {
  location     = "eastus2" # Decision on #12: one region, US-only sales (P5).
  environments = toset(["dev", "uat", "prod"])
  repo         = "repo:DWFullen/Freeside"
  tags = {
    owner       = "sprawl"
    cost-center = "freeside"
    data-class  = "internal"
  }

  # The only roles the apply identities may grant (ABAC on RBAC Administrator, ADR 0012).
  grantable_roles = [
    "7f951dda-4ed3-4680-a7ca-43fe172d538d", # AcrPull
    "8311e382-0749-4cb8-b61a-304f252e45ec", # AcrPush
    "4633458b-17de-408a-b874-0445c86b69e6", # Key Vault Secrets User
    "12338af0-0e69-4776-bea7-57ae8d297424", # Key Vault Crypto User
    "ba92f5b4-2d11-453d-a403-e96b0029c9fe", # Storage Blob Data Contributor
    "b7e6dc6d-f1e8-4753-8033-0f276bb0955b", # Storage Blob Data Owner: the worker reads Defender's scan-result tags on the quarantine container only (#37)
    "db58b8e5-c6ad-4a2a-8342-4190687cbf4a", # Storage Blob Delegator
    "3913510d-42f4-4e42-8a64-420c390055eb", # Monitoring Metrics Publisher
    local.email_sender_role_id,             # Freeside Email Sender (below): the worker sends email, and nothing else (ADR 0017)
  ]
  # Fixed, so the ABAC condition and the platform module can name it before it exists.
  email_sender_role_id = "a13c22d2-fc4b-4fb4-9236-5ef70a4acd9d"

  grantable_list = join(", ", local.grantable_roles)
  rbac_condition = <<-EOT
    (
     (
      !(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})
     )
     OR
     (
      @Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${local.grantable_list}}
     )
    )
    AND
    (
     (
      !(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})
     )
     OR
     (
      @Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${local.grantable_list}}
     )
    )
  EOT

  oidc = {
    issuer   = "https://token.actions.githubusercontent.com"
    audience = ["api://AzureADTokenExchange"]
  }

  # Ops Key Vault secrets CI reads, per environment and identity (ADR 0012 rule 6).
  ops_secrets = merge([
    for env in local.environments : {
      "${env}-plan"  = { env = env, identity = "plan", secret = "cloudflare-api-token-${env}-read" }
      "${env}-apply" = { env = env, identity = "apply", secret = "cloudflare-api-token-${env}-write" }
    }
  ]...)
}

data "azapi_client_config" "current" {}

module "tfstate_rg" {
  source           = "Azure/avm-res-resources-resourcegroup/azurerm"
  version          = "0.5.0"
  name             = "rg-freeside-tfstate"
  location         = local.location
  enable_telemetry = false
  tags             = merge(local.tags, { env = "shared" })
}

module "identity" {
  for_each = { for pair in setproduct(tolist(local.environments), ["plan", "apply", "push"]) : "${pair[0]}-${pair[1]}" => { env = pair[0], kind = pair[1] } }

  source              = "Azure/avm-res-managedidentity-userassignedidentity/azurerm"
  version             = "0.6.0"
  name                = "id-freeside-${each.key}"
  location            = local.location
  resource_group_name = module.tfstate_rg.name
  enable_telemetry    = false
  tags                = merge(local.tags, { env = each.value.env })

  # plan: pull requests (dev only) and main. apply: its GitHub Environment only (ADR 0012).
  # push: the images workflow on main only (#40); it can push images, never deploy them.
  federated_identity_credentials = each.value.kind == "push" ? {
    main = { name = "github-main", issuer = local.oidc.issuer, audience = local.oidc.audience, subject = "${local.repo}:ref:refs/heads/main" }
    } : each.value.kind == "plan" ? merge(
    {
      main = { name = "github-main", issuer = local.oidc.issuer, audience = local.oidc.audience, subject = "${local.repo}:ref:refs/heads/main" }
    },
    each.value.env == "dev" ? {
      pr = { name = "github-pull-request", issuer = local.oidc.issuer, audience = local.oidc.audience, subject = "${local.repo}:pull_request" }
    } : {}
    ) : {
    environment = { name = "github-environment-${each.value.env}", issuer = local.oidc.issuer, audience = local.oidc.audience, subject = "${local.repo}:environment:${each.value.env}" }
  }
}

module "env_rg" {
  for_each = local.environments

  source           = "Azure/avm-res-resources-resourcegroup/azurerm"
  version          = "0.5.0"
  name             = "rg-freeside-${each.key}"
  location         = local.location
  enable_telemetry = false
  tags             = merge(local.tags, { env = each.key })

  role_assignments = {
    plan_reader = {
      role_definition_id_or_name = "Reader"
      principal_id               = module.identity["${each.key}-plan"].principal_id
      principal_type             = "ServicePrincipal"
    }
    apply_contributor = {
      role_definition_id_or_name = "Contributor"
      principal_id               = module.identity["${each.key}-apply"].principal_id
      principal_type             = "ServicePrincipal"
    }
    # The environment's one registry is in this group; AcrPush can't deploy.
    push_acr = {
      role_definition_id_or_name = "AcrPush"
      principal_id               = module.identity["${each.key}-push"].principal_id
      principal_type             = "ServicePrincipal"
    }
    apply_rbac_admin = {
      role_definition_id_or_name = "Role Based Access Control Administrator"
      principal_id               = module.identity["${each.key}-apply"].principal_id
      principal_type             = "ServicePrincipal"
      condition                  = local.rbac_condition
      condition_version          = "2.0"
    }
  }
}

resource "random_string" "suffix" {
  # Not a secret: storage and vault names are global, so they get a short random suffix.
  length  = 6
  special = false
  upper   = false
}

module "tfstate" {
  source           = "Azure/avm-res-storage-storageaccount/azurerm"
  version          = "0.11.2"
  name             = "stfreesidetf${random_string.suffix.result}"
  location         = local.location
  parent_id        = module.tfstate_rg.resource_id
  enable_telemetry = false
  tags             = merge(local.tags, { env = "shared", data-class = "confidential" })

  account_replication_type          = "ZRS"
  account_sku_name                  = "Standard_ZRS"
  shared_access_key_enabled         = false
  default_to_oauth_authentication   = true
  infrastructure_encryption_enabled = true
  allow_nested_items_to_be_public   = false
  min_tls_version                   = "TLS1_2"

  # Public endpoint, Entra-only: GitHub-hosted runners must reach it (ADR 0012, a listed deviation).
  public_network_access_enabled = true
  network_rules                 = null

  blob_properties = {
    versioning_enabled                = true
    delete_retention_policy           = { enabled = true, days = 30 }
    container_delete_retention_policy = { enabled = true, days = 30 }
  }

  lock = { kind = "CanNotDelete", name = "tfstate-no-delete" }

  containers = merge(
    { bootstrap = { name = "bootstrap" } },
    {
      for env in local.environments : env => {
        name = env
        role_assignments = {
          plan = {
            role_definition_id_or_name = "Storage Blob Data Reader"
            principal_id               = module.identity["${env}-plan"].principal_id
            principal_type             = "ServicePrincipal"
          }
          apply = {
            role_definition_id_or_name = "Storage Blob Data Contributor"
            principal_id               = module.identity["${env}-apply"].principal_id
            principal_type             = "ServicePrincipal"
          }
        }
      }
    }
  )
}

module "ops_vault" {
  source           = "Azure/avm-res-keyvault-vault/azurerm"
  version          = "0.13.2"
  name             = "kv-freeside-ops-${random_string.suffix.result}"
  location         = local.location
  parent_id        = module.tfstate_rg.resource_id
  tenant_id        = var.tenant_id
  enable_telemetry = false
  tags             = merge(local.tags, { env = "shared", data-class = "confidential" })

  sku_name                   = "standard"
  purge_protection_enabled   = true
  soft_delete_retention_days = 90

  # Public endpoint protected by RBAC per secret: CI must reach it (ADR 0012 rule 6).
  public_network_access_enabled = true
  network_acls                  = null

  role_assignments = {
    operator = {
      role_definition_id_or_name = "Key Vault Secrets Officer"
      principal_id               = data.azapi_client_config.current.object_id
    }
  }
}

# Per-secret read access for CI, once the operator has created the secrets (README.md).
resource "azurerm_role_assignment" "ops_secret" {
  # No AVM module: a role assignment on one Key Vault secret, outside any module's own resource.
  for_each = var.ops_secrets_ready ? local.ops_secrets : {}

  scope                = "${module.ops_vault.resource_id}/secrets/${each.value.secret}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = module.identity["${each.value.env}-${each.value.identity}"].principal_id
  principal_type       = "ServicePrincipal"
}

# The narrowest role Microsoft documents for sending Azure Communication
# Services email with Entra ID (#17, ADR 0017). The built-in alternative,
# Communication and Email Service Owner, can also read the access keys; this
# role can't (no listKeys). Contributor can't create role definitions, so it
# lives here, run by the subscription Owner.
# No AVM module: AVM has no role definition module.
resource "azurerm_role_definition" "email_sender" {
  role_definition_id = local.email_sender_role_id
  name               = "Freeside Email Sender"
  scope              = "/subscriptions/${var.subscription_id}"
  description        = "Send email through an Azure Communication Services resource with Entra ID. No access keys."

  permissions {
    actions = [
      "Microsoft.Communication/CommunicationServices/Read",
      "Microsoft.Communication/CommunicationServices/Write",
      "Microsoft.Communication/EmailServices/write",
    ]
    not_actions = []
  }

  assignable_scopes = [for rg in module.env_rg : rg.resource_id]
}
