# infra/bootstrap

Creates what every environment's Terraform needs before it can run (ADR 0012):

| Resource | Name | Notes |
|---|---|---|
| State resource group | `rg-freeside-tfstate` | Separate from every environment |
| State storage account | `stfreesidetf<suffix>` | Entra ID only (shared keys off), ZRS, versioning, 30-day blob and container soft delete, infrastructure encryption, `CanNotDelete` lock. Containers `bootstrap`, `dev`, `uat`, `prod` |
| Environment resource groups | `rg-freeside-dev`, `rg-freeside-uat`, `rg-freeside-prod` | One subscription, one resource group per environment (decision on #12). Mainnet resources only in `prod` |
| CI identities | `id-freeside-<env>-plan`, `id-freeside-<env>-apply` | GitHub OIDC only, no client secrets. Roles below |
| Ops Key Vault | `kv-freeside-ops-<suffix>` | CI-only secrets (the Cloudflare tokens), RBAC per secret, purge protection |

| Identity | Federated subjects | Roles |
|---|---|---|
| `id-freeside-<env>-plan` | `repo:DWFullen/Freeside:ref:refs/heads/main`, plus `:pull_request` for dev | Reader on `rg-freeside-<env>`; Storage Blob Data Reader on the `<env>` state container; Key Vault Secrets User on `cloudflare-api-token-<env>-read` |
| `id-freeside-<env>-apply` | `repo:DWFullen/Freeside:environment:<env>` | Contributor on `rg-freeside-<env>`; Role Based Access Control Administrator there, limited by an ABAC condition to the roles the app needs; Storage Blob Data Contributor on the `<env>` state container; Key Vault Secrets User on `cloudflare-api-token-<env>-write` |

It is run **once, by the operator, from their own machine**. CI never plans or
applies it, and no Claude session runs it.

## Before you start

- An Azure subscription and the Owner role on it (Owner is needed to create role assignments).
- Azure CLI signed in: `az login --tenant <tenant-id>`, then `az account set --subscription <subscription-id>`.
- Terraform 1.16.4 exactly (`terraform version`).
- The Cloudflare API tokens are created later (#39, #44). Bootstrap does not need them.

The tenant and subscription IDs are passed as environment variables and are
never written to a file in the repository:

```sh
export TF_VAR_tenant_id=<tenant-id>
export TF_VAR_subscription_id=<subscription-id>
```

## 1. First apply, on local state

```sh
cd infra/bootstrap
terraform init
terraform plan -out=bootstrap.tfplan
terraform apply bootstrap.tfplan
rm bootstrap.tfplan
```

Read the plan before applying. It should create about 40 resources and change
or destroy nothing.

## 2. Move the state into the storage account it created

Create `infra/bootstrap/backend.tf` (it is not committed; the names stay out of
the repository):

```hcl
terraform {
  backend "azurerm" {
    use_azuread_auth = true
  }
}
```

Then migrate, and delete the local copies once the migration succeeds:

```sh
terraform init -migrate-state \
  -backend-config="resource_group_name=rg-freeside-tfstate" \
  -backend-config="storage_account_name=$(terraform output -raw tfstate_storage_account)" \
  -backend-config="container_name=bootstrap" \
  -backend-config="key=bootstrap.tfstate"
rm terraform.tfstate terraform.tfstate.backup
```

Run `terraform output -raw tfstate_storage_account` **before** `init -migrate-state`
if your shell can't read the local state afterwards. Your own user needs
Storage Blob Data Contributor on the account for this step:

```sh
az role assignment create --assignee "$(az ad signed-in-user show --query id -o tsv)" \
  --role "Storage Blob Data Contributor" \
  --scope "$(az storage account show -n <account> -g rg-freeside-tfstate --query id -o tsv)/blobServices/default/containers/bootstrap"
```

## 3. Ops secrets (after the Cloudflare tokens exist, #39)

Create one read token and one write token per environment, as #39 describes,
and store each value straight from your clipboard (never in a file or shell
history):

```sh
az keyvault secret set --vault-name <ops-vault> --name cloudflare-api-token-dev-read --value "$(pbpaste)"
```

Names: `cloudflare-api-token-<env>-read` and `cloudflare-api-token-<env>-write`
for `dev`, `uat` and `prod`. Then grant each CI identity its one secret:

```sh
terraform apply -var=ops_secrets_ready=true
```

## 4. GitHub settings

From `terraform output`:

| GitHub | Kind | Value |
|---|---|---|
| `AZURE_TENANT_ID` | Secret | The tenant ID (a secret only so logs mask it) |
| `AZURE_SUBSCRIPTION_ID` | Secret | The subscription ID (same reason) |
| `TFSTATE_RESOURCE_GROUP` | Variable | `tfstate_resource_group` |
| `TFSTATE_STORAGE_ACCOUNT` | Variable | `tfstate_storage_account` |
| `OPS_KEY_VAULT` | Variable | `ops_key_vault` |
| `AZURE_CLIENT_ID_<ENV>_PLAN` | Variable | `identities["<env>-plan"]`, for DEV, UAT, PROD |
| `AZURE_CLIENT_ID_<ENV>_APPLY` | Variable | `identities["<env>-apply"]`, for DEV, UAT, PROD |

Create the GitHub Environments `dev`, `uat` and `prod`, limited to the `main`
branch, with required reviewers on `uat` and `prod` (#41, #42). The Terraform
workflow skips every plan and apply until `AZURE_CLIENT_ID_DEV_PLAN` is set.

## Changing bootstrap later

Same as above from step 1, but `terraform init` with the `-backend-config`
flags from step 2. Changes here are rare: new environments, new grantable
roles for the apply identities, or provider bumps.
