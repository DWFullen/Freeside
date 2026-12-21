# ADR 0010: Payout config signing with Nostr keys pinned by NIP-05

| Field | Value |
|---|---|
| Status | Accepted (D11, D16 on 2026-12-21; implemented in #87) |
| Date | 2026-12-21 |
| Overrides | None |
| Sources | `project.md` §2 (P4, P8, P9), §4.2; D11, D16; [`docs/instructions/payments.md`](../instructions/payments.md) (the spec) |

## Context

- The platform hosts every developer's watch-only BTCPay store and builds every checkout. A host that can swap a merchant's xpub, Lightning Address or Strike handle can redirect sales, and nobody would notice until the developer missed payments.
- The threats are, in order: someone who can write to the platform database (SQL injection, a leaked app credential, an insider), someone who has taken over a developer's platform account, and a full compromise of the app server.
- A check that lives only in the database can be rewritten by the first threat. A check that lives only in the app can be skipped by the third. Something outside both is needed.
- Developers already need a Nostr key (§3.3 of `project.md`) and most have a domain they control.

## Decision

1. **Every payout config is signed by the developer's Nostr key** (BIP-340 Schnorr over secp256k1, NIP-01 event). The signed payload (`payments.md` §3.1) holds every rail, account, priority, the canonical host, network, developer ID, a sequence number with a link to the previous config, and `not_before` for the P4 delay. It is hashed with RFC 8785 canonical JSON.
2. **The key is pinned outside the database** through NIP-05 on the developer's own HTTPS host (`/.well-known/nostr.json`, no redirects). The pin is fetched live at submission and at checkout, and cached only in process memory (10 minutes; a last good pin is used for up to 24 hours if the site can't be reached; a wrong answer refuses at once).
3. **Checkout re-verifies everything** from the stored event and the decrypted payload before it creates a payment request: signature, hash, environment, binding, live pin and the relay-watcher freeze. Any failure refuses that developer's sale, with **no failover** to another rail, and writes a ledger row and a Critical log.
4. **Commitments go to public Nostr relays** as a regular event of **kind 8811**, with an `alt` tag (NIP-31) and tags that repeat the payload's host, network, developer, seq, `not_before`, identifier and the previous event. Only the salted payload hash is published, never an account (`AGENTS.md` invariant 8). A config is accepted only after at least 2 relays (from at least 3 configured, run by different operators) answer OK, and the chain is republished daily.
5. **Configs and bindings are insert-only** in the database (triggers refuse UPDATE and DELETE for the app role). The active config is computed: the highest `seq` whose `not_before` has passed. A new config must be `seq + 1`, name the current event as `prev`, and set `not_before` at least 72 hours ahead (the first config has nothing to redirect and may be active at once).
6. **A worker watches the relays.** If they hold a valid event by the developer's key with a higher `seq` than the platform has, or a different event at the same `seq`, that developer's checkout and payout changes are frozen until an operator reviews it.
7. **A public transparency endpoint** (`/.well-known/freeside/payout-configs/{developerId}`) shows the binding, the active and pending events and the chain, for the developer's own `freeside-watch` and anyone else.

### Event kind

Kind **8811**, chosen on 2026-12-21 after checking the Nostr registry of kinds (`nostr-protocol/registry-of-kinds`, `schema.yaml`): it is a regular kind (1000–9999), not listed there, and outside the NIP-90 job ranges. If a registered use appears, a new kind needs a new ADR, because published commitments can't be re-kinded.

## Options considered

| Option | Why rejected |
|---|---|
| Passkey step-up and a delay only | The database writer can insert a destination directly. Nothing outside the platform could tell |
| Key pinned in the database (trust on first use) | The same writer replaces the key and signs their own config |
| A pin hosted by Freeside for developers without a domain | Puts the key back under the platform's control. Any developer-controlled HTTPS host (for example GitHub Pages) is accepted instead (`payments.md` §5.2) |
| NIP-78 app data (kind 30078 / 78) | Relays are asked to serve it only to its author, and the addressable kind keeps only the latest version, so the history disappears (`payments.md` §3.2) |
| Publishing the config itself | Publishes the xpub, and with it the developer's full payment history |
| Failing over to another rail when verification fails | An attacker who breaks one rail's config would push sales to the rail they control |

## Consequences

- A database-only attacker can't redirect a sale: a config not signed by the pinned key is refused, and inserting a new binding is caught by the live pin. The worst they can do is stop that developer's sales, which is loud.
- A full app-server compromise can still skip these checks. It is **detected**, not prevented: the developer's site and the relays hold commitments the attacker can't forge, and `freeside-watch` compares them.
- A developer whose site is down for more than a day can't sell until it's back. That is the price of keeping the pin outside the platform.
- A stolen Nostr key can sign a new config, but it still waits 72 hours, sends notices (#86) and shows on the relays, where the watcher and the developer see it.
- Every checkout makes one HTTPS request to the developer's host at most every 10 minutes.

## Follow-ups

- #76: Nostr key registration at onboarding, and the old key endorsing a binding change.
- #86: passkey step-up, notices on every channel, and cancelling a pending change.
- `freeside-watch` CLI and the developer-side signer (`payments.md` §7).
- The relay list (placeholder `nostr-relays`) before launch.
