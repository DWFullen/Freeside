# Runbook: a stuck or ambiguous invoice

**When:** an order sits in `PaymentSeen` or `Confirming` longer than expected, or lands in review (`needs_review`): a backward transition (`Settled → Invalid`), a late or partial payment, an overpayment past the threshold, a dual-rail double payment, or a LUD-21 "settled" without a valid preimage.

**Rule:** ambiguous state is never granted automatically (invariant 15). Nothing here grants anything by hand except an operator's Accept, which still requires the rail to report the order paid.

1. **Find it.** `/operator` lists orders in review with the reason. For one that's only slow, find the order and its invoice in the ledger by correlation ID (one ID carries from checkout to download, #122): search the `ContainerAppConsoleLogs` table in Log Analytics for that ID.
2. **Ask the rail, not the buyer.** Reconciliation re-fetches every open invoice every 5 minutes (`Reconciliation:PollInterval`), the same path a webhook takes. If it hasn't moved:
   - On-chain: in BTCPay, open the invoice and check its payments and confirmations. Confirmations wait on blocks; a buyer's low fee can take hours. Don't mark anything paid in BTCPay unless the transaction is really there: a manual mark becomes a `manuallyMarked` review with your identity.
   - Strike: check the invoice state in the Strike dashboard.
   - LUD-21: the `verify` URL is polled; a missing preimage stays unpaid.
3. **Decide in `/operator`** with a passkey step-up and a reason (both go to the ledger):
   - **Accept:** the rail shows the full amount settled under the settlement policy. The entitlement is granted once.
   - **Revoke:** the payment is invalid or was reversed. The entitlement is frozen or revoked; the buyer can be offered a refund (`refund-requests`).
4. **Over- or underpaid:** the order is flagged. Excess above the threshold, a duplicate dual-rail payment and an expired underpayment are refunded by the **developer** to an address the buyer supplies (P1, invariant 11). The platform never sends funds.
5. **Daily drift** (`reconciliation_drift`) shows up in `/operator` as Drift. A `misrouted-sale` row means a sale settled into a platform account: treat it as an incident (P1) and see [secret-compromise.md](secret-compromise.md).

**Exercised:** on regtest by `BtcpayRailRegtestTests` and `FailoverRegtestTests` (pay, mine, settle, late and partial pay), and by `ReconciliationTests` (a settlement found by polling, drift rows). The operator Accept and Revoke are covered by the operator console tests. Not yet on UAT.
