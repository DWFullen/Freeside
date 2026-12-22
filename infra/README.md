# infra

Terraform for Freeside (ADR 0012). Nothing here is applied from a Claude
session; plans and applies run in GitHub Actions (`.github/workflows/terraform.yml`)
or, for `bootstrap`, on the operator's own machine.

| Root | What | Run by |
|---|---|---|
| [`bootstrap/`](bootstrap/README.md) | State storage, environment resource groups, CI identities, ops Key Vault | The operator, once |
| `envs/dev`, `envs/uat`, `envs/prod` | Each environment: `modules/platform` (network, monitoring, Key Vault and keys, registry, Postgres, budget; #36), then Container Apps and Front Door (#37) | CI: plan on PRs (dev) and main, apply on main through GitHub Environments |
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
