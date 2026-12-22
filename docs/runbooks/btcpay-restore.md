# Runbook: restoring BTCPay from backup

**When:** the Start9 node is lost, its disk fails, or BTCPay's data is corrupt. Sales continue meanwhile on Strike and LUD-21 rails; the on-chain rail's breaker opens and checkout fails over (P8).

The procedure and the twice-yearly drill are in [btcpay-start9-setup.md §6](btcpay-start9-setup.md#6-backups-and-restore-drill). In an incident:

1. **Fail over first.** Set `DISABLED_RAILS_<ENV>` to `["btcpay-onchain"]` and run the environment's Terraform apply, so no checkout waits on a dead rail. (The breaker opens by itself too; the kill switch makes it explicit.)
2. **Restore** the latest encrypted StartOS backup onto the replacement node (`btcpay-start9-setup.md` §6.3), then let Bitcoin Core sync.
3. **Rescan** every store's wallet (Wallet → Settings → Rescan). Raise the gap limit first, above the longest run of expired invoices, or paid invoices look unpaid ([wallet-restore.md](wallet-restore.md)).
4. **Reconnect:** if the onion address changed, set the new `btcpay-base-url` in Key Vault (secret procedure in [azure-first-deploy.md §8](azure-first-deploy.md#8-app-secret-values)). Run the worker's `check-btcpay` command: it checks the network, the store and the keys without printing them.
5. **Re-enable:** clear `DISABLED_RAILS_<ENV>` and apply. Reconciliation then re-fetches every open on-chain invoice; anything paid during the outage settles normally.
6. **Record** the time taken in the drill log ([restore-drills.md](restore-drills.md)).

**Exercised:** pending. The first drill is #124.
