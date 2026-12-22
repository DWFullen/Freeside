# Runbook: losing the ACH provider

**When:** the ACH provider drops the platform, freezes it, or its API is down for days.

**What keeps working (P8):** all sales. Fee collection is the platform's revenue, not part of any sale. Developers with a mandate are never paused because the platform can't collect (P7, P8): fees keep accruing in their fee accounts.

1. **Nothing pauses on its own.** While the provider is down, the debit scheduler retries each announced debit on its next pass with the same idempotency key, and a provider failure is never treated as a returned debit. With no provider configured at all, it logs a warning and stops; fees accrue. Confirm in `/operator` that no new sales pauses appeared. If one did, end it there with the reason "ACH provider outage".
2. **Tell developers** that collection is paused and fees are accruing, and that they can top up the prepaid pool in bitcoin if they'd like to keep the balance down. The pool is closed-loop (P2).
3. **Choose a replacement** (D12: a provider that explicitly allows adult content and crypto-adjacent businesses). Each developer re-links their bank through the new provider's tokenized linking; the platform never handled raw account numbers, so there's nothing to migrate.
4. **Resume:** the first debit after the switch collects what accrued, announced 2 banking days ahead as usual. For large balances, split the collection over cycles.

**Exercised:** pending. `FeeDebitsTests` covers returns and re-presentments; a provider-outage test with the fake collector is part of the UAT drill.
