# Operator setup checklist: from main to the first test of the website

| Field | Value |
|---|---|
| For | Doug (the operator). Every step needs your accounts, money or approval, so none of it runs from a Claude session |
| Last checked | 2026-12-28, against `main` with the email adapter (#17) |
| Order | Top to bottom. Steps marked *parallel* can run at the same time as the one before |
| Detail | [`azure-first-deploy.md`](azure-first-deploy.md) (Azure, GitHub, Cloudflare, DNS, images) and [`btcpay-start9-setup.md`](btcpay-start9-setup.md) (BTCPay) |
| Costs | Estimates as of 2026-12-22, US list prices, `eastus2`, before taxes and before any usage beyond light testing. Each row says where its number comes from. Check the [Azure pricing calculator](https://azure.microsoft.com/pricing/calculator/) before you apply |

## The steps

| # | Step | Issue | Where | Time |
|---|---|---|---|---|
| 1 | **Repo rules on `main`:** require a PR; require the checks that run on every PR: `build-test`, `regtest`, `repo-checks`, `analyze (csharp)`, `analyze (actions)` and `dependency-review`; block force pushes. Don't require `terraform-static` or `images`: they only run when infra or app files change, and a required check that never runs blocks the PR forever | [#41](https://github.com/DWFullen/Freeside/issues/41) | [Settings → Rules](https://github.com/DWFullen/Freeside/settings/rules) | 10 min |
| 2 | **Repo security:** Dependabot alerts and security updates, secret scanning with push protection, private vulnerability reporting, actions pinned to full SHAs, code-scanning default setup off | [#42](https://github.com/DWFullen/Freeside/issues/42) | [Settings → Advanced Security](https://github.com/DWFullen/Freeside/settings/security_analysis) | 10 min |
| 3 | **Entra operator group** with you in it (it becomes the Postgres and Key Vault administrator) | [#43](https://github.com/DWFullen/Freeside/issues/43) | [Entra → Groups](https://entra.microsoft.com/#view/Microsoft_AAD_IAM/GroupsManagementMenuBlade/~/AllGroups) | 5 min |
| 4 | **Azure bootstrap:** `az login`, run `infra/bootstrap` (state account, ops Key Vault, plan/apply/push identities, the three resource groups, the email sender role), migrate its state, delete the local state file. If you already ran it before 2026-12-28, apply it once more for the new email sender role | [#43](https://github.com/DWFullen/Freeside/issues/43) | Your machine; [`infra/bootstrap/README.md`](../../infra/bootstrap/README.md) | 30 min |
| 5 | **GitHub variables, secrets and Environments** from the bootstrap outputs (nine client IDs: plan, apply and push for each environment); Environments `dev`, `uat`, `prod` limited to `main`, with you as required reviewer on `uat` and `prod` | [#43](https://github.com/DWFullen/Freeside/issues/43) | [Settings → Secrets and variables](https://github.com/DWFullen/Freeside/settings/variables/actions), [Environments](https://github.com/DWFullen/Freeside/settings/environments) | 20 min |
| 6 | **Cloudflare:** account ID as a variable; two R2-scoped API tokens per environment into the ops Key Vault (`cloudflare-api-token-<env>-read` and `-write`); re-apply bootstrap with `ops_secrets_ready=true` | [#44](https://github.com/DWFullen/Freeside/issues/44) | [Cloudflare dashboard → API tokens](https://dash.cloudflare.com/profile/api-tokens) | 20 min |
| 7 | **First dev apply:** re-run the Terraform workflow on `main`, read the "address → action" summary. Dev applies without approval; start with dev only | [#43](https://github.com/DWFullen/Freeside/issues/43) | [Actions → Terraform](https://github.com/DWFullen/Freeside/actions/workflows/terraform.yml) | 30 min |
| 8 | **DNS** for `dev.freesidegames.com`: the TXT and CNAME records from the dev outputs, at your DNS host | runbook step 7 | Your registrar | 10 min + propagation |
| 9 | **R2 S3 credentials** for the dev bucket (read; read-write for the worker) into the app Key Vault | [#44](https://github.com/DWFullen/Freeside/issues/44) | Cloudflare R2 → Manage API tokens | 15 min |
| 10 | **Signet BTCPay for dev** on a machine you control (not the Start9 node), then its four secrets into the dev app Key Vault and the store ID variable | [#45](https://github.com/DWFullen/Freeside/issues/45) | [`btcpay-start9-setup.md`](btcpay-start9-setup.md) step 10 | 1–2 h plus signet sync |
| 11 | *Nothing to do for dev:* **email** works from the first apply through Azure Communication Services with the worker's managed identity, from an Azure-managed address (decided on #17, ADR 0017). For uat and prod, after their apply: add the four DNS records from `email_dns_records` and one DMARC record, then set `EMAIL_DOMAIN_STATE_<ENV>` to `dns-set`, apply, and to `verified` once Azure shows all four records verified, apply | [#17](https://github.com/DWFullen/Freeside/issues/17) | runbook step 11, then DNS | 20 min + DNS |
| 12 | **Images:** set `ACR_LOGIN_SERVER_DEV`, run the Images workflow, copy its `APP_IMAGES_DEV` JSON into that variable, re-run the apply, start the migrate job | [#40](https://github.com/DWFullen/Freeside/issues/40) | runbook step 9 | 30 min |
| 13 | **Operator account:** sign in to `https://dev.freesidegames.com` with a passkey, copy your account ID from `/account` into the repository variable `OPERATOR_ACCOUNT_IDS_DEV` as a JSON list (`["…"]`), re-run the apply | [#80](https://github.com/DWFullen/Freeside/issues/80) | runbook step 10 | 10 min |
| 14 | **First test of the website on dev** (signet coins only) | — | Your browser | — |
| 15 | Later, for uat and prod: steps 7 to 13 again with your approval on each apply (`_UAT` and `_PROD` variables), and BTCPay on the Start9 node for prod ([#45](https://github.com/DWFullen/Freeside/issues/45)) | — | — | — |
| 16 | Before public launch: ask Azure Support to **raise the email sending limits** for `freesidegames.com` (default 100 an hour, shared by every environment) | [#17](https://github.com/DWFullen/Freeside/issues/17) | runbook step 11.6 | 15 min + Microsoft's reply |
| 17 | Before real sales: run the **database restore drill** once on uat (Actions → Database restore drill; it creates a temporary billed server for about an hour and deletes it) and log it in [`restore-drills.md`](restore-drills.md) | [#124](https://github.com/DWFullen/Freeside/issues/124) | [Actions](https://github.com/DWFullen/Freeside/actions/workflows/db-restore-drill.yml) | 1 h |

Optional variables you can leave unset: `DISABLED_RAILS_<ENV>` is the payment-rail kill switch for incidents ([runbooks](README.md)), and `OPERATOR_IP_RANGES` opens operator access from an IP range while debugging.

Not needed for the first test: Strike (#3), the ACH provider (#4), counsel (#126), DMCA agent registration (#128) and trademark clearance (#8). They are needed before public launch.

## Monthly cost by environment

Labels: **Documented** = Microsoft's or Cloudflare's own page; **Third-party** = a pricing aggregator citing list prices; **Estimate** = my arithmetic or a figure I couldn't confirm on a live page, to check in the calculator.

| Item | dev | uat | prod | Source |
|---|---|---|---|---|
| Front Door base fee | $35 (Standard) | $330 (Premium) | $330 (Premium) | Documented ([pricing](https://azure.microsoft.com/pricing/details/frontdoor/)). Premium is what allows managed WAF rules and Private Link to internal apps |
| Postgres compute | ~$12 (B1ms) | ~$25 (B2s) | ~$260 (D2ds_v5 with zone-redundant HA, $130 × 2) | Third-party ([Spare Cores](https://sparecores.com/database/azure/Standard_D2ds_v5), [Bytebase](https://www.bytebase.com/dbcost/azure-flexible/instance/D2ds_v5/)) |
| Postgres storage and backups | ~$4 | ~$4 | ~$25 (64 GiB × 2, geo backup) | Third-party (~$0.115/GiB-month) and Estimate |
| Container Apps (web scales to zero in dev/uat; worker always on, 0.75 vCPU and 1.5 GiB with its Tor sidecar) | ~$20–60 | ~$20–60 | ~$60–150 (web min 1, zone redundant) | Free grant Documented ([pricing](https://azure.microsoft.com/pricing/details/container-apps/)); rates Estimate (idle vs active billing decides the range) |
| Container Registry | ~$20 (Standard) | ~$20 (Standard) | ~$50 (Premium) | Estimate (the live page showed no figures) |
| Private endpoints (Key Vault, Postgres, quarantine blob) | ~$22 | ~$22 | ~$22 | Estimate (~$7.30 each) |
| Log Analytics and Application Insights | ~$5–20 (cap 1 GB/day) | ~$10–40 (cap 2 GB/day) | ~$30–100 (cap 5 GB/day) | Estimate (~$2.30/GB; the daily cap is the ceiling) |
| Key Vault (HSM keys, operations) | ~$3 | ~$3 | ~$3 | Estimate |
| Defender for Storage on the quarantine account | ~$10 + $0.15/GB scanned | same | same | Per-GB rate Documented in 2023 ([Microsoft](https://techcommunity.microsoft.com/t5/azure-security-center/azure-defender-for-storage-price-estimation-dashboard/ba-p/2429724)); per-account fee Estimate |
| Cloudflare R2 | $0 under 10 GB, then $0.015/GB-month; downloads $0 | same | same | Documented ([R2 pricing](https://developers.cloudflare.com/r2/pricing/)) |
| Email (Azure Communication Services) | cents | cents | $0.25 per 1,000 emails + $0.12 per GB | Documented, labelled illustrative by Microsoft ([ACS email pricing](https://learn.microsoft.com/azure/communication-services/concepts/email-pricing)) |
| **Total, roughly** | **~$130–210** | **~$440–510** | **~$810–960** | |
| Budget alert set in code (#16) | $150 | $300 | $600 | `infra/envs/*/main.tf` |

Shared, once: the bootstrap state account and ops Key Vault, a few dollars a month (Estimate). Your Start9 node and the domain are already paid for.

## Costs to decide before uat and prod

The budgets in code are below these estimates. They only send alerts and never stop anything, so nothing breaks, but they would alert every month.

- **uat:** Front Door Premium alone ($330) is over its $300 budget. Recommended: run uat like dev (Standard tier, public Container Apps ingress that still accepts only requests carrying our Front Door ID) until the launch rehearsal, then switch it to Premium for a few weeks to match prod. That saves about $295 a month.
- **prod:** about $810–960 against a $600 budget. Options: raise the budget to $1,000; or start prod without Postgres HA (saves about $130) and turn HA on before real sales. Recommended: keep HA and Premium, because prod holds the ledger and faces the internet, and set the budget to $1,000.

You don't need to decide either one for the first dev test.
