# ADR 0011: Account and authenticator model, and the permanent Lightning Login host

| Field | Value |
|---|---|
| Status | Proposed |
| Date | 2026-09-27 |
| Overrides | None |
| Sources | `project.md` §3.3 |

> Stub. The decision below is summarized from `docs/instructions/project.md`, which is authoritative until this ADR is written out and accepted. Structure: [`0000-template.md`](0000-template.md).

## Context

_To be written._

## Decision

An account has one or more authenticators: passkey, email, Nostr, Lightning Login. Developers must enroll a passkey and a Nostr key. The Lightning Login callback host is fixed permanently, because wallets derive the login key from the domain (LUD-05).

**The canonical host is `freesidegames.com`** (D18, decided 2026-12-21; the operator registered it). It is permanent in three places:
- the **passkey RP ID** (`Auth:Passkeys:ServerDomain`): changing it orphans every registered passkey;
- the **Lightning Login host**: changing it gives every Lightning Login user a new key and a different account;
- the **payout config `host`** field (`payments.md`): changing it invalidates every signed config.

Production serves `https://freesidegames.com` with the RP ID `freesidegames.com`, and sends email from `freesidegames.com`. Dev and UAT get their own subdomains as both origin and RP ID, so a test passkey is never scoped to the production name. `freeside.games` was not registered; if it is later, it may only redirect to the canonical host.

## Options considered

_To be written. `project.md` records some rejected options inline._

## Consequences

_To be written._

## Open items

D18 resolved: `freesidegames.com`. The rest of this ADR is still to be written out.
