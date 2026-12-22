# Runbook: restoring a wallet, and the gap limit

**Who:** a developer restoring their own payout wallet, or the operator restoring the platform's (cold storage or the platform BTCPay store's xpub). Freeside never holds a seed (invariant 1), so a restore always happens in wallet software, with a seed from offline backup.

**The gap-limit problem.** Freeside gives every order a fresh address (invariant 9). Expired, unpaid checkouts use addresses up too. Wallets stop looking after a run of unused addresses (the gap limit, often 20). If more than 20 checkouts in a row expired, a restored wallet stops scanning before it reaches later payments, and the funds look missing. They aren't: the wallet just hasn't looked far enough.

1. **Find the longest run.** The developer dashboard shows the derived addresses (`project.md` §4.2). For the platform store, BTCPay shows the current derivation index (Wallet → Settings). Use a gap limit larger than that index, or than the number of invoices since the last paid one. When unsure, use 1,000.
2. **Restore with that gap limit.**
   - Sparrow: File → New Wallet, enter the seed or descriptor, then Settings → Advanced → Gap limit.
   - Electrum: `wallet.gap_limit` in the console, then let it rescan.
   - BTCPay (platform store): Wallet → Settings → Rescan with the larger gap limit.
   - Bitcoin Core: import the descriptor with a `range` covering the index, then `rescanblockchain`.
3. **Check** the restored balance against the sales in the developer's dashboard, or the platform ledger.
4. **Never** move or reuse an xpub because of a restore. A change of payout destination goes through P4 (signature, delay, notices).

**Exercised:** pending. Run once on regtest with 30 expired invoices before one paid one, and record the result.
