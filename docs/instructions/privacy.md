# Privacy: data map, retention and deletion

| Field | Value |
|---|---|
| Layer | 3 (topic file). Follows `AGENTS.md` invariant 10 and §4.10, and `project.md` §3.3 and §6 |
| Status | Accepted 2026-12-22 (#127). Retention periods marked *counsel* are defaults until counsel confirms them (#126) |
| Public notice | [`docs/policies/privacy.md`](../policies/privacy.md), served at `/policies/privacy` |

## 1. Principles

- Collect only what a sale, a download, tax records or the law needs. No names, postal addresses, phone numbers, birth dates or ID documents. No IP addresses are stored.
- No third-party trackers or analytics on any page. No personal data in processor metadata: a BTCPay invoice carries only the order reference and a correlation ID.
- Payment links (address or txid ↔ order) are personal data. They stay in the app database and are never logged (`LogRedactor`, #122).
- The append-only ledger refers to accounts only by opaque ID, so it never has to be rewritten to delete someone.

## 2. Data map

| Data | Where | Why | Who can read it |
|---|---|---|---|
| Email address (buyer or developer) | `users.email`, `login_links` | Sign-in links, receipts, security notices | The app; operators through the database only |
| Passkey public keys | `user_passkeys` | Sign-in | The app |
| Age attestation (a timestamp, no ID) | `users.age_attested_at`, or an encrypted guest cookie | Age gate for mature titles (D15) | The app |
| Buyer's declared US state and ZIP | `orders.buyer_us_state`, `orders.buyer_zip` | Sales-tax sourcing and the US-only rule (P5) | The app; tax reports aggregate by state |
| IP-derived country and region (not the IP) | `orders.geo_*` | Geo evidence for P5 | The app |
| Orders, entitlements, downloads | `orders`, `order_lines`, `entitlements`, `downloads` | Ownership and delivery | The app; the developer sees their own orders without the buyer's account |
| Payment links: invoice, address, amounts | `rail_invoices`, `lnurl_invoices`, ledger amounts | Settlement and reconciliation | The app |
| Refund destination and buyer note | `refund_requests.destination`, `buyer_note` | Paying a refund (invariant 11) | The app; the developer while the refund is open |
| Guest claim codes | `claim_code_states` (hash only) | Guest checkout (§5.1) | The app |
| Developer identity: display name, site, Nostr public key, NIP-05 | `developers`, `developer_applications`, `payout_bindings` | Storefront and payout signing (P4). Public by design | Public |
| Developer payout descriptors | `onchain_payout_stores`, `payout_configs` (encrypted) | Payouts (P9). Confidential (invariant 8) | The app only |
| ACH mandate | `fee_mandates` (provider token, no bank numbers) | Fee collection | The app |
| DMCA notices and counter-notices | `dmca_notices` | 17 U.S.C. § 512 | Operators; forwarded to the other party as the statute requires |
| Webhook bodies | `inbox_messages.payload` | Processing, then replay protection | The app, cleared on schedule (§3) |
| Outbound email | `outbox_messages` (address encrypted) | Delivery | The worker |
| Logs and metrics | Log Analytics / Application Insights | Operations | Operators. Redacted at source (#122) |

Third parties that see personal data in the course of their job: the email provider, Azure Communication Services (addresses and message text, data at rest in the US, tracking off; ADR 0017), Cloudflare R2 (the downloader's IP address when a signed URL is fetched), Azure (hosting), the buyer's own wallet and the bitcoin network (payments are public on-chain). The geolocation provider, once chosen, gets the IP only to look it up.

## 3. Retention schedule

| Data | Kept for | How |
|---|---|---|
| Account email, passkeys, age attestation | Until the account is deleted | Account deletion (§4) |
| Login links | 1 day after use or expiry | `PrivacyRetention`, daily |
| Refund destination and buyer note | 180 days after the refund completes or is declined | `PrivacyRetention`, daily |
| Orders, ledger, receipts, state and ZIP | 7 years (*counsel*: tax and records obligations) | Not deleted yet; the purge job comes with counsel's answer |
| Webhook bodies | 35 days after processing (90 if Dead); dedupe key 400 days | `queue_cleanup()` (#135) |
| Jobs and outbox rows | 7 to 90 days, see the README | `queue_cleanup()` (#135) |
| Logs | 30 days | Log Analytics table retention (Terraform) |
| DMCA notices | 3 years after the last action (*counsel*) | Manual for now |
| Developer records | For as long as owners can download their builds (P3) | Developer closure, through support |

## 4. Deletion path

A buyer deletes their own account at `/account/delete` (`AccountDeletion`).

1. They prove presence: a fresh passkey step-up, or, with no passkey, a link sent to their email that works for 30 minutes and only until the account changes.
2. Refused for a developer account (closure goes through support, so buyers keep their builds, P3) and while a refund is in progress.
3. In one transaction: the email, user name, age attestation, passkeys, external logins, tokens, claims and login links are removed; the account row stays, locked, as `deleted-<id>`; the account's refund destinations and notes are cleared; one `account.deleted` ledger row is added.
4. A last notice goes to the old address, and the session ends.

What stays: orders and entitlements under the opaque account ID, with the declared state and ZIP for tax records, and the ledger, which never held personal data. Receipts carry no personal data either, so the buyer's exported receipts keep proving their purchases.

Guest purchases have no account: the buyer holds the claim code, and only its hash is stored.

## 5. Open items

- Counsel confirms the 7-year records period and the DMCA period (#126). The purge job for old orders follows that answer.
- The privacy notice is a draft until counsel signs off, and names a contact address once the email provider is set up (#17).
