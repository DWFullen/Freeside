# Runbook: a Strike account freeze

**When:** Strike freezes or closes the platform's Strike Business account, or its API refuses our key. This stops the Strike rail for every developer at once, the platform's Lightning receiving, and USD settlement (`project.md` §4.6).

**What keeps working (P8):** sales. Every developer has a self-custodial backup (P9). The Strike breaker opens after 3 failed invoice creations, or at once on a credentials refusal, and every replica fails over together within seconds (#137). Fees keep accruing; nobody is paused for the platform's own problem (P7, P8).

1. **Make it explicit:** set `DISABLED_RAILS_PROD` to `["strike"]` and run the prod Terraform apply. Checkouts stop trying Strike at all, so no buyer waits 5 seconds on it.
2. **Check the failover:** `/operator` and the `rail.breaker` ledger rows show the opening. Developers whose checkout moves get one email each (`rail.route`, at most hourly). Check that a test checkout for a Strike-primary developer shows their backup.
3. **Platform revenue:** listing fees and pool top-ups fall back to the platform BTCPay store (`Platform:Payments:OnchainStoreId`), on-chain only. ACH settlement into Strike stops; if the ACH provider pays into Strike, change its payout account to the conventional business bank account (§4.6).
4. **Talk to Strike.** Ask why, and whether funds held for the platform are released. Developer sale funds were never in the platform's account (P1); each developer's own Strike account is between them and Strike.
5. **Recovery:** when the account works again, clear `DISABLED_RAILS_PROD` and apply. The breaker's trials close it after 3 good invoice creations. If Strike won't restore it, D8's alternative decides the long-term rail; the backups carry sales indefinitely.

**Exercised:** failover is covered by `CheckoutRailsTests` and `FailoverRegtestTests` (Strike outage moves every developer to their backups). The kill-switch apply is pending on UAT.
