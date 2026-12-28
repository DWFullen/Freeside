# Placeholders

Everything the code stubs out because we don't have the account, key or decision yet. Each entry is marked `PLACEHOLDER(<id>)` at the point in code or configuration where the real value plugs in.

**CI keeps this file and the code in step** (`tools/ci/check-placeholders.sh`, run by the `repo-checks` job). The last column, **In code**, says whether the marker exists yet:
- `yes`: `PLACEHOLDER(<id>)` must appear in the code.
- `no`: it must not appear yet. The PR that adds the marker sets the row to `yes` in the same change.

Every marker in the code must have a row. Markdown files, `docs/` and `tools/ci/` are not scanned.

Rules (`docs/plans/phase-0.md`, ADR 0012, ADR 0013):

- A stand-in `Fake` implements `IFakeService` and is registered with `AddFake<TService, TFake>()`. It is allowed only when `Bitcoin:Network=regtest`; any other network fails at startup.
- Secret values never go in the repo, in Terraform state or in plaintext pipeline variables. Secrets are listed here by **name** (Key Vault secret name, config key); an operator sets the value.
- Non-secret identifiers (tenant, subscription and client IDs) also stay out of the repo, because the repo is public. They are passed as GitHub variables or `TF_VAR_*` environment variables.
- BTCPay runs on the operator's Start9 node, outside Azure (ADR 0013). Until a BTCPay placeholder is filled for an environment, the BTCPay rail's breaker stays open there. It never falls back to a fake.

## Phase 0

**Filled:** `domain` is `freesidegames.com` (D18, ADR 0011, 2026-12-21). Production sets `Auth:PublicOrigin`, `Auth:Passkeys:ServerDomain` and `Email:From` in `appsettings.Production.json`. Front Door custom domains (PR 8c): `freesidegames.com` (prod), `uat.freesidegames.com` and `dev.freesidegames.com`, in each environment's `locals`. The R2 CORS origin is the same host per environment (PR 9). Still to come:, and the Lightning Login host (Phase 2), which is the same name.

"PR" is the Phase 0 PR that introduces the placeholder into code. Until then the entry is only planned.

| id | What you provide | Where it plugs in | Stand-in until then | Blocks | PR | In code |
|---|---|---|---|---|---|---|
| `azure-tenant-subscriptions` | Entra tenant ID; the one subscription that holds every environment (decision on #12) | `TF_VAR_*` when running `infra/bootstrap`; GitHub secrets `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` for CI (secrets only so logs mask them) | None. Terraform CI runs `init -backend=false` and `validate` only | Bootstrap, every plan and apply | 8a | yes |
| `tfstate-backend` | State storage account and resource group names (bootstrap outputs) | GitHub variables → `terraform init -backend-config=…` | `init -backend=false` | Plan, apply | 8a | no |
| `gh-oidc-variables` | Client IDs of the `plan` and `apply` identities per environment (bootstrap outputs) | GitHub repository and environment variables `AZURE_*` | Plan and apply jobs are skipped | Plan, apply | 8a | no |
| `operator-entra-group` | Object ID of an Entra security group named `freeside-operators`, with you in it (Postgres Entra administrator) | GitHub variable `OPERATOR_ENTRA_GROUP_ID` → `TF_VAR_operator_group_object_id`. An identifier, so it stays out of the public repo | None: plans fail validation until it is set | 8b plan and apply | 8b | yes |
| `email-provider` | Decided (#17, ADR 0017): Azure Communication Services with the worker's managed identity, no secret. What's left for you: DNS records for the uat and prod sending domains, then `EMAIL_DOMAIN_STATE_<ENV>` (runbook `azure-first-deploy.md` step 11) | Terraform sets `Email:Adapter=Acs`, `Email:Acs:*` and `Email:From`; GitHub variable `EMAIL_DOMAIN_STATE_<ENV>` (`dns-set`, then `verified`). `email-smtp-password` stays only for an SMTP relay | Mailpit (real SMTP, local and CI only). Azure environments send from the Azure-managed domain until their own is verified | Email from `freesidegames.com` in prod, `mail.uat.freesidegames.com` in uat | 7 | no |
| `btcpay-base-url` | BTCPay's onion URL per environment (`http://<address>.onion`): your Start9 node for prod, the signet host for dev and uat (ADR 0013) | Key Vault secret `btcpay-base-url`. Treated as a secret: StartOS onion services have no client authorization, so the address alone reaches BTCPay's login page | Regtest BTCPay in compose (`http://127.0.0.1:49392`) | The BTCPay rail outside regtest | 6 | yes |
| `operator-accounts` | Your Freeside account ID (and any other operator's), after you sign in and add a passkey | GitHub variable `OPERATOR_ACCOUNT_IDS_<ENV>` → `TF_VAR_operator_account_ids` → the `Operators:AccountIds` app setting, never the database (#80) | No operators: `/operator` is a 404 for everyone | The review queue | 80 | yes |
| `front-door-dns` | At your DNS host, per environment: a CNAME from the host to the Front Door endpoint and the TXT record `_dnsauth.<host>` (both are Terraform outputs). The apex `freesidegames.com` needs a DNS host that flattens a CNAME at the apex (an ALIAS or ANAME record) | Your DNS host | The `*.azurefd.net` endpoint name | The custom domain and its managed certificate | 8c | no |
| `app-secrets-ready` | After setting each app Key Vault secret's value, its name in the GitHub variable `APP_SECRETS_READY_<ENV>` (a JSON list) | `TF_VAR_secrets_ready` | The secret isn't referenced, so the feature it serves stays off (fails closed) | Each secret's feature | 8c | no |
| `btcpay-signet-host` | A signet BTCPay (`btcpayserver-docker`) on a machine you control, for dev and uat. The Start9 package is mainnet only ([#132](https://github.com/DWFullen/Freeside/issues/132)) | `btcpay-base-url` for dev and uat | None: rail off in dev and uat | Signet end-to-end tests (`AGENTS.md` §7.2) | 8d | no |
| `btcpay-api-key` | A Greenfield API key per environment with minimal permissions, created on the node by the runbook | Key Vault secret `btcpay-api-key` | Regtest BTCPay in compose (the smoke test creates its own key) | The BTCPay rail outside regtest | 6 | yes |
| `btcpay-webhook-secret` | The webhook secret for the platform store, per environment, created on the node by the runbook | Key Vault secret `btcpay-webhook-secret-platform` | Regtest BTCPay in compose | Webhooks outside regtest | 6 | yes |
| `btcpay-platform-store-id` | The platform store's ID on each environment's BTCPay (not a secret) | GitHub variable `BTCPAY_PLATFORM_STORE_ID_<ENV>` → `Btcpay:Stores:0:StoreId`, set only once `btcpay-base-url` and `btcpay-api-key` are ready; the webhook secret is wired only with it | Regtest BTCPay in compose | The platform fallback store and its webhooks outside regtest | 8d | yes |
| `btcpay-provisioning-key` | A second Greenfield API key per environment, made by the same BTCPay user as `btcpay-api-key`, with only `btcpay.store.canmodifystoresettings` (#83). It creates developers' watch-only stores and can change any store's xpub, so only the worker gets it | Key Vault secret `btcpay-provisioning-key` → `Btcpay:ProvisioningApiKey` on the **worker only**. The web host refuses to start with it set (`project.md` P4) | Regtest BTCPay in compose (the regtest fixture creates its own) | Developer on-chain stores outside regtest | #83 | yes |
| `btcpay-mainnet-xpub` | Watch-only xpub/descriptor for the platform's fallback store | Set in BTCPay on your node by the operator. **Never** in config, the repo or Terraform state (`AGENTS.md` invariant 8) | Throwaway regtest xpub generated by tests | Prod top-up fallback path | 8d | no |
| `strike-api` | Strike API key and webhook secret (D8) | Key Vault secrets `strike-api-key`, `strike-webhook-secret` | `FakeStrikeRail` | The Strike rail | 6 | yes |
| `strike-business` | The platform's Strike Business handle for receiving its own Lightning payments (listing fees, top-ups; `project.md` §4.6, D8) | `Platform:Payments:StrikeAccount` (not secret) | `FakeStrikeRail` with any handle; on-chain through `Platform:Payments:OnchainStoreId` | Lightning payments to the platform | #110 | yes |
| `ach-provider` | ACH provider credentials and webhook secret (D12) | Key Vault secrets `ach-api-key`, `ach-webhook-secret` | `FakeFeeCollector` | ACH fee collection | 6 | yes |
| `cloudflare-account-id` | Cloudflare account ID | GitHub variable `CLOUDFLARE_ACCOUNT_ID` → `TF_VAR_cloudflare_account_id` | None: plans fail validation until it is set | R2 plan and apply | 9 | yes |
| `cloudflare-api-token` | A read-only and a read-write API token per environment | Ops Key Vault secrets `cloudflare-api-token-<env>-read` and `-write` → `CLOUDFLARE_API_TOKEN` in CI | None | R2 plan and apply | 9 | no |
| `r2-s3-credentials` | R2 access key ID and secret per environment, created outside Terraform | App Key Vault secrets `r2-access-key-id`, `r2-secret-access-key` | `FakeArtifactStore` (local disk, regtest only; `Artifacts:Adapter=Fake`) | Downloads in Azure | 9 | yes |
| `r2-s3-write-credentials` | A second R2 access key per environment, scoped to object read and write on the builds bucket, for the worker only; plus an indefinite bucket lock on the `sha256/` prefix so a published build can't be overwritten or deleted (#108) | Worker Key Vault secrets `r2-write-access-key-id`, `r2-write-secret-access-key` → `Artifacts:R2:WriteAccessKeyId`, `WriteSecretAccessKey` | `FakeArtifactStore` (local disk, read-only files, regtest only) | Build promotion in Azure | 9 | yes |
| `quarantine-storage` | The quarantine storage account's blob endpoint per environment, its private `quarantine` container, a CORS rule allowing `PUT` from the site's origin, and roles for the app identities: the web's `Storage Blob Data Contributor` (commit, read, user-delegation keys) and the worker's `Storage Blob Data Owner` or a custom role with blob tag read (Defender's scan result tags). Defender for Storage on-upload malware scanning on it with index-tag results, soft delete of malicious blobs, and a monthly cap sized for the expected uploads (#37, #106) | `Uploads:Azure:ServiceUri` (not secret); managed identity, so no key | `FakeQuarantineStore` (local disk, regtest only; `Uploads:Adapter=Fake`); Azurite in tests | Build uploads in Azure | 8c | yes |

## Known for Phase 1 (not yet in code)

| id | What is needed | Notes | In code |
|---|---|---|---|
| `rate-source` | Choice of exchange-rate source(s) (Q10) | `AGENTS.md` §4.3: record the source, alert on failure, never fall back silently | no |
| `geoip` | IP geolocation provider and licence | P5 geo evidence | yes |
| `sanctions-screening` | OFAC screening source or provider | Developer onboarding (`project.md` §5) | no |
| `csam-hash-matching` | Known-CSAM hash-matching vendor and access | Title curation (`project.md` §5, §6) | no |
| `receipt-signing-key` | The Key Vault EC-HSM P-256 key that signs receipts (ADR 0015); `Receipts:KeyVaultKeyId` | `project.md` §7 | yes |
| `nostr-relays` | Relay list for payout-config commitments (D16): at least 3 `wss://` relays run by different operators | `project.md` P4; `payments.md` §6.2; `Payouts:Signed:Relays` | yes |
| `developer-agreement` | Counsel-approved developer agreement text and its version (#126) | Developer application (#75), `DeveloperAgreement` | yes |
