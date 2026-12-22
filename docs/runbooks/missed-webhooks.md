# Runbook: missed webhooks and replay

**When:** the webhook-rejection alert fires (`freeside.webhooks.rejected`), inbox lag rises (`freeside.queue.lag`), a Dead inbox row appears (`freeside.queue.dead`), or BTCPay shows failed deliveries.

**Why it's safe:** every delivery is verified, persisted, then processed from the inbox. Duplicates are dropped by `(source, dedupe key)` for 400 days (#135). Each handler re-fetches the invoice before acting, so a replayed or late delivery can't move a payment the wrong way. Reconciliation polls open invoices every 5 minutes anyway, so a missed webhook delays a sale by minutes, not forever.

1. **Rejections by reason** (`reason` tag on the metric):
   - `bad-signature`: the webhook secret in Key Vault doesn't match BTCPay's. Rotate both together ([secret-compromise.md](secret-compromise.md), `btcpay-webhook-secret-platform`). Never turn verification off.
   - `unknown-store`: a store not in `Btcpay:Stores`, or a developer store not yet provisioned. Check the store ID.
   - `too-large`, `malformed`, `no-invoice`: not from BTCPay, or a BTCPay change. Check the BTCPay version against the regtest pins.
2. **Replay from BTCPay:** Store → Settings → Webhooks → the webhook → Recent deliveries → **Redeliver**. Replays are safe (dedupe plus re-fetch).
3. **Strike / LUD-21:** no replay needed. Reconciliation polls Strike; `LnurlVerifyPoller` polls LUD-21.
4. **A Dead inbox row** was tried 10 times. Its error is in `inbox_messages.last_error` and the worker log at Error. Fix the cause, then in `/operator` → **Failed background work**, confirm with your passkey and **Retry** it with a reason (#248). The row goes back through the normal queue with its attempts reset, so it never runs twice at once, and the retry is a ledger row with your name. The same works for Dead jobs and outbox emails. Rows older than 90 days can't be retried, because retention has cleared their payload; for a BTCPay webhook, redeliver from BTCPay instead (a redelivery has a new delivery ID, so it isn't dropped as a duplicate).
5. **Confirm:** the order moves, `freeside.queue.lag` drops, and the daily drift report shows nothing new.

**Exercised:** contract tests (`BtcpayWebhookEndpointTests` and `BtcpayWebhookTests`: bad signature, missing secret, replay, out of order) and `ReconciliationTests` (a dropped webhook is caught), and Dead-row retry in `QueueProcessorTests` and `OperatorConsoleTests`. On UAT: pending.
