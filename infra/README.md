# infra

Terraform for Freeside (ADR 0012). Nothing here is applied from a Claude
session; plans and applies run in GitHub Actions (`.github/workflows/terraform.yml`)
or, for `bootstrap`, on the operator's own machine.

| Root | What | Run by |
|---|---|---|
| [`bootstrap/`](bootstrap/README.md) | State storage, environment resource groups, CI identities, ops Key Vault | The operator, once |
| `envs/dev`, `envs/uat`, `envs/prod` | Each environment: `modules/platform` (network, monitoring, Key Vault and keys, registry, Postgres, budget; #36), then Container Apps and Front Door (#37) | CI: plan on PRs (dev) and main, apply on main through GitHub Environments |
| `modules/artifacts` | The R2 builds bucket: CORS, abort-multipart-only lifecycle, bucket lock (#39) | Not a root |
| `modules/platform` | Shared configuration called by every environment root. Environment differences live in each root's `locals`, never in `.tfvars` | Not a root |

## Checks on every pull request

`terraform fmt`, `init -backend=false`, `validate`, TFLint with the azurerm
ruleset (`.tflint.hcl`), Checkov (`.checkov.yaml`), `tools/ci/tf-lock-check.sh`
(three-platform provider hashes) and `tools/ci/tf-guard.sh` (no credential
generators, `enable_telemetry = false` on every AVM module, exact pins).

Dependabot opens one PR per Terraform bump with `linux_amd64` hashes only.
Before merging, add the other two platforms in that root:

```sh
terraform providers lock -platform=linux_amd64 -platform=darwin_arm64 -platform=windows_amd64
```

## Deviations from the reference configuration

ADR 0012 (Modules, rule 5) sets the reference: each module's most
security-complete example plus the Bicep AVM `waf-aligned` test. Every
deviation is listed here with its reason.

| Root | Resource | Deviation | Reason |
|---|---|---|---|
| bootstrap | State storage account | Public endpoint (Entra ID only, shared keys off), no private endpoint | GitHub-hosted runners must reach it (ADR 0012, State backend) |
| bootstrap | Ops Key Vault | Public endpoint, RBAC only, no private endpoint | Same: CI reads the Cloudflare tokens from it (ADR 0012, Secrets rule 6) |
| bootstrap | Everything | One subscription with a resource group per environment, not a subscription per environment | Decision on #12. `AGENTS.md` §6.1 allows separate resource groups at minimum. Mainnet resources exist only in `rg-freeside-prod` |
| bootstrap | Ops Key Vault | No diagnostic settings | The Log Analytics workspace belongs to each environment and does not exist yet at bootstrap. Activity log still records control-plane access |
| all envs | Log Analytics, App Insights | No Azure Monitor Private Link Scope; public ingestion and query endpoints | Local and shared-key auth are off, so ingestion needs Entra (Monitoring Metrics Publisher) and queries need RBAC. A private link scope changes DNS for all of Azure Monitor in the VNet and adds cost, for little gain once keys are useless |
| all envs | App Key Vault | Public endpoint with the firewall closed (`default_action = Deny`, no bypass); operator IP ranges are opened only while setting secret values | The app uses the private endpoint. Operators have no network path into the VNet (no Bastion or VPN, ADR 0013), and secret values must never pass through Terraform (ADR 0012 rule 2) |
| all envs | App Key Vault keys | Created with `azapi` through Resource Manager, not the AVM module's `keys` input | The module uses the Key Vault data plane, which CI runners can't reach through the closed firewall. Key material never leaves the HSM either way |
| dev, uat | Container registry | Standard SKU: no zone redundancy, no private endpoint, export allowed | Cost. Images are public builds of a public repo |
| all envs | Container registry | Public endpoint (admin user and anonymous pull off, Entra RBAC only) | GitHub-hosted runners push images (PR 10) |
| dev, uat | Postgres | Burstable SKU, no high availability, no geo-redundant backup, 7-day PITR | Cost; signet test data only. Prod is General Purpose, zone-redundant HA, geo-redundant backup, 35-day PITR |
| dev, uat | Resource locks | None on the vault and database | So test environments can be torn down. Prod has `CanNotDelete` locks, and both keys have `prevent_destroy` everywhere |
| dev | Container Apps environment | External (public ingress), reachable from Front Door only by the NSG's `AzureFrontDoor.Backend` rule and the app's `X-Azure-FDID` check | Front Door Standard has no Private Link (R6). uat and prod are internal, behind Front Door Premium Private Link |
| dev | Front Door WAF | Standard: custom rules only (per-IP rate limit, method allow list), no managed rule sets | Managed rules need Premium (about $330 a month base, R6) |
| uat, prod | Front Door Private Link | The connection to the Container Apps environment must be approved once after the first apply | Azure creates it pending; approving it is an operator step (`docs/runbooks/azure-first-deploy.md`) |
| all envs | Container Apps | Consumption workload profile only, no dedicated profiles | Cost. The environment is a workload-profile environment, so dedicated profiles can be added without recreating it |
| all envs | Quarantine storage | Public endpoint (Entra only, shared keys off, user-delegation SAS) | Developers' browsers upload straight to it with a short-lived SAS (#104). CORS allows `PUT` from the site's own origin only |
| all envs | Quarantine storage | No blob versioning, 7-day soft delete | Quarantined uploads are transient. Promoted builds live in R2 under content-addressed paths |
| all envs | Worker identity | Storage Blob Data Owner on the quarantine container | It reads Defender's scan verdict, a blob index tag, which only the Owner data role includes. Scoped to that one container |
| dev, uat | R2 bucket lock | Objects under `sha256/` locked for 30 days, not indefinitely | So test buckets can be emptied. Prod locks them indefinitely (#108, P3) |
| all envs | R2 S3 credentials | Created by the operator in the Cloudflare dashboard, not by Terraform | Their secret is derived from the token value and would land in state (ADR 0012 rule 5) |
| all envs | NSGs | Outbound Internet TCP 443 and 587 allowed from the apps subnet | The app calls Strike, Nostr relays, developers' NIP-05 hosts, R2 and the mail provider, and Tor uses guards on 443 only (PR 8c). Everything else is denied |

## Keys the providers read back

ADR 0012, Secrets rule 4. Each one is made useless by turning off the
authentication it would grant, and `tools/ci/tf-guard.sh` fails a change that
turns it back on.

| Root | Value in state | Why it can't be used |
|---|---|---|
| bootstrap | None | The state account has shared-key access off, and the ops vault holds no keys |
| envs/* | Log Analytics primary and secondary shared keys | `local_authentication_enabled = false` and shared-key retrieval off |
| envs/* | App Insights instrumentation key and connection string | `local_authentication_disabled = true`: ingestion needs an Entra token |
| envs/* | Container registry admin password output | `admin_enabled = false`, so there is no admin user |
| envs/* | Key Vault keys | Only public keys and URIs. Private keys are non-exportable HSM keys |
| envs/* | Container Apps environment and apps | No keys: the environment logs through Azure Monitor (no workspace key), and secrets are Key Vault references by name |
| envs/* | Quarantine storage keys | Shared-key access is off, so the account keys can't be used |

## Inputs that live in GitHub, not the repository

| GitHub variable | Feeds | Set by |
|---|---|---|
| `OPERATOR_ENTRA_GROUP_ID` | Postgres Entra administrator | The operator, once |
| `OPERATOR_IP_RANGES` | App Key Vault firewall (JSON list) | The operator, only while setting secret values, then cleared |
| `APP_SECRETS_READY_<ENV>` | Which app Key Vault secrets are wired into the apps (JSON list) | The operator, after setting each secret's value |
| `BTCPAY_PLATFORM_STORE_ID_<ENV>` | The platform store's BTCPay ID. Used only once `btcpay-base-url` and `btcpay-api-key` are ready | The operator ([BTCPay runbook](../docs/runbooks/btcpay-start9-setup.md) step 4) |
| `APP_IMAGES_<ENV>` | `{"web","worker","tor"}` image references by digest | The operator, from the Images workflow's push summary (deploys on the next approved apply) |
| `ACR_LOGIN_SERVER_<ENV>` | The environment's registry (`registry_login_server` output); the Images workflow pushes there | The operator, after the first apply |
| `AZURE_CLIENT_ID_<ENV>_PUSH` | The push identity (bootstrap `identities` output): AcrPush on the environment's resource group, federated on `main` only | The operator, after bootstrap |

Until `APP_IMAGES_<ENV>` is set, an environment has its network, data,
Container Apps environment and Front Door profile, but no apps or origin.
