# Runbook: a suspected key or secret compromise

**When:** a secret was exposed (a log, a screenshot, a laptop), an alert suggests misuse (a `misrouted-sale` drift row, a payout-config freeze, unexpected Key Vault access), or someone left who held a value.

**First:** assume it was used. Rotate first, investigate after. Don't paste any value into chat, an issue or a log. Set new values only through [azure-first-deploy.md §8](azure-first-deploy.md#8-app-secret-values) (clipboard → `az keyvault secret set`). The apps pick up a new version on restart (Key Vault references).

| Secret (Key Vault name) | What an attacker can do with it | Rotate |
|---|---|---|
| `btcpay-api-key` | Create and read invoices on every store | BTCPay → Account → API Keys: create a new key with the same permissions (`btcpay-start9-setup.md` §3), set it, restart, then revoke the old one |
| `btcpay-provisioning-key` (worker only) | Change a store's xpub, redirecting a developer's on-chain sales | Same as above, **at once**. Then check every store's derivation scheme against the developers' signed configs: checkout already refuses a mismatch and freezes (P4), so look for freezes in `/operator` |
| `btcpay-webhook-secret-platform` | Forge webhooks. They'd be re-fetched before acting, so they can't grant anything, only add noise | Generate a new secret in BTCPay's webhook settings and in Key Vault together. Expect `bad-signature` rejections until both match; redeliver anything missed ([missed-webhooks.md](missed-webhooks.md)) |
| `btcpay-base-url` | Reach BTCPay's login page over Tor | Can't rotate the onion address without a new BTCPay hidden service. Make sure BTCPay admin has 2FA and registration is off (`btcpay-start9-setup.md` §2) |
| `strike-api-key`, `strike-webhook-secret` | Create invoices on the platform's Strike account | Strike keys never expire: revoke in the Strike dashboard, create a new one, set it. Meanwhile `DISABLED_RAILS_<ENV>=["strike"]` ([strike-freeze.md](strike-freeze.md)) |
| `ach-api-key`, `ach-webhook-secret` | Start or cancel fee debits | Revoke at the provider and replace. Fees accrue meanwhile ([ach-provider-loss.md](ach-provider-loss.md)) |
| `email-smtp-password` | Send mail as freesidegames.com | Rotate at the provider. Check its send log |
| `r2-access-key-id`, `r2-secret-access-key` (read) | Read builds | Cloudflare → R2 → Manage API tokens: roll, set, restart |
| `r2-write-access-key-id`, `r2-write-secret-access-key` (worker) | Write new objects. The bucket lock stops overwrites and deletes of published builds | Roll as above. List objects written since the exposure and compare with `builds` |
| Data Protection key (`data-protection`, an HSM key) | Decrypt cookies, outbox email bodies, encrypted payout payloads | Rotate the Key Vault key (new version). Everyone is signed out. Old payloads stay readable through the key ring |
| Receipt signing key (`receipt-signing`, HSM) | Sign fake receipts | Can't be exported from the HSM. If misuse is suspected, add a new key version, publish it in `/.well-known/freeside-receipt-keys.json`, and record the old key's last valid date (ADR 0015) |
| Cloudflare tokens (`cloudflare-api-token-<env>-*`, ops vault) | Change R2 and DNS | Roll in Cloudflare, set in the ops vault |
| A developer's Nostr key | Sign a payout change for that developer | Any change still waits out the P4 delay, with notices on every channel, so the developer has time to object. Moving to a new key is itself a payout change (`payments.md` §5.1), so it goes through the same delay. The relay watcher freezes the developer's checkout if it sees conflicting signed configs (`payments.md` §6), and an operator lifts that freeze from `/operator` |

**Afterwards:** write what happened, when, and what was rotated in a private incident record (not a public issue). If a sale might have gone to the wrong place, the developer is told.

**Exercised:** pending on UAT. Rotate `btcpay-api-key` and `btcpay-webhook-secret-platform` once, end to end.
