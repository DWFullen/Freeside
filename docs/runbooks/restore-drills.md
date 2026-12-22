# Runbook: restore drills (app database and BTCPay)

`AGENTS.md` §7.5 asks for backups with a **tested** restore. This page has the procedure for both drills and the log of every run. A drill that isn't logged here didn't happen.

## 1. App database (Azure Postgres Flexible Server)

**Backups:** point-in-time restore is on for every environment (Terraform, `postgres_backup_days`): 7 days in dev and uat, 35 days plus geo-redundant backup in prod.

**Drill, quarterly in prod and after any major Postgres upgrade:**

1. Run the **Database restore drill** workflow (Actions → Database restore drill → Run workflow), and pick the environment. The GitHub Environment asks for your approval, because it creates a billed server for an hour or two.
2. The workflow ([`tools/drills/db-restore-drill.sh`](../../tools/drills/db-restore-drill.sh)) does the following:
   1. It restores the server to 15 minutes ago, as `<server>-drill`.
   2. It gives the copy a private endpoint beside the source's.
   3. It starts the `restore-check` job. The worker's `check-restore` command compares the live database with the copy at the copy's newest ledger row: migrations, ledger row count, a SHA-256 over every ledger row, and the counts of orders, entitlements, receipts and accounts. It prints counts and the hash, never row data.
   4. It deletes the endpoint and the copy, whatever the result.
3. Copy the summary row (restore point, durations, result) into the log below. If the check failed, the job's output in Log Analytics (`ContainerAppConsoleLogs`, the restore-check job) shows which numbers differ. Treat that as an incident: backups you can't restore aren't backups.

**To confirm on the first run** (*Hypothesis*):
- a restore copies the server's Entra administrators, so the migrator identity can sign in to the copy;
- the apply identity may create a server and a private endpoint in the resource group;
- `az postgres flexible-server restore` keeps the source's settings that the private endpoint needs.

If any of these fails, the workflow stops and cleans up. Fix it and record what changed here.

**Cost:** roughly one to two hours of the environment's Postgres SKU, plus storage for that time. That's cents in dev and a few dollars in prod.

## 2. BTCPay on the Start9 node

**Backups:** StartOS encrypted backups of the BTCPay package, kept off the node ([btcpay-start9-setup.md §6](btcpay-start9-setup.md#6-backups-and-restore-drill)). They hold developers' xpubs, which are confidential (invariant 8). Store the backup drive like a secret, and keep it apart from any signing-device seed.

**Drill, every 6 months and after each StartOS major update. Never on the live node:**

1. Use the **signet host** or spare hardware, with no connection to production. Note the start time.
2. StartOS → System → Restore from Backup. Pick the backup drive, decrypt it, and restore BTCPay Server and Bitcoin Core.
3. Let Bitcoin Core sync. On spare hardware for a mainnet backup, a pruned node still takes hours; note how long.
4. **Rescan every store, always.** It isn't documented whether StartOS's backup includes NBXplorer's state, so don't rely on it. For each store, go to Wallet → Settings, raise the gap limit above the longest run of expired invoices ([wallet-restore.md](wallet-restore.md)), then run Rescan.
5. **Check:** each store's invoice list and balance match production. Pick a developer store and check that its first receive addresses match the ones the developer's dashboard shows from their signed config.
6. Note the end time, then wipe the spare or reset the signet host.

**Target:** restored and usable within hours (`AGENTS.md` §6.3). If it takes longer, write down what slowed it.

## 3. Drill log

| Date (UTC) | Drill | Environment / hardware | Restore point | Time to restore | Time to verify | Result | By |
|---|---|---|---|---|---|---|---|
| | | | | | | *No drill run yet (#124)* | |
