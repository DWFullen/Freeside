# infra

Terraform for Freeside (ADR 0012). Nothing here is applied from a Claude
session; plans and applies run in GitHub Actions (`.github/workflows/terraform.yml`)
or, for `bootstrap`, on the operator's own machine.

| Root | What | Run by |
|---|---|---|
| [`bootstrap/`](bootstrap/README.md) | State storage, environment resource groups, CI identities, ops Key Vault | The operator, once |
| `envs/dev`, `envs/uat`, `envs/prod` | Each environment (PRs 8b and 8c, #36 and #37) | CI: plan on PRs (dev) and main, apply on main through GitHub Environments |
| `modules/` | Shared configuration called by the environment roots | Not a root |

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

## Keys the providers read back

None in `bootstrap`: the state account has shared-key access off, and the Key
Vault holds no keys. Environment roots list theirs here as they are added
(ADR 0012, Secrets rule 4).
