# ADR 0014: Build manifests are signed by the developer's pinned Nostr key

| Field | Value |
|---|---|
| Status | Accepted (2026-12-22, under Doug's standing acceptance of recommendations that follow best practice) |
| Date | 2026-12-22 |
| Overrides | None |
| Sources | `AGENTS.md` §2 (invariant 13), §5.2, §7.3; `project.md` §3.1, §5, §7; ADR 0010; decision issue [#18](https://github.com/DWFullen/Freeside/issues/18); [NIP-01](https://github.com/nostr-protocol/nips/blob/master/01.md), [NIP-07](https://github.com/nostr-protocol/nips/blob/master/07.md), [NIP-05](https://github.com/nostr-protocol/nips/blob/master/05.md), [BIP340](https://github.com/bitcoin/bips/blob/master/bip-0340.mediawiki) |

## Context

- Invariant 13 needs every downloadable build to ship with a SHA-256 checksum and a signed manifest. #18 asked for the scheme and the signer. Its criteria: buyers verify offline; key management light enough for small developers; a maintained .NET library for verification (we never implement primitives, §7.3); signing that works from CI later.
- Every developer already holds a **Nostr key** (BIP340 Schnorr over secp256k1), pinned off-platform by NIP-05 on their own site, and signs their payout configs with it (ADR 0010, P4). The app already verifies those signatures with NBitcoin (*Observed*: `NostrEvent.Verify`), and checks the live pin at use time.
- A manifest signed by a key **the platform holds** proves only that the platform served the bytes. A manifest signed by **the developer** proves the developer published those exact bytes, and someone who can write to our database or storage can't forge it, for the same reason as ADR 0010.

## Decision

1. **The developer signs** each build's manifest at upload, with their NIP-05-pinned Nostr key, as a Nostr event of **kind 8812** (`BuildManifest.Kind`, a regular kind next to the payout commitment's 8811). The signer is any NIP-07 extension in the browser, or any Nostr signer whose signed event is pasted back (NIP-46 bunkers, `nak`, CI scripts).
2. **The event:**
   - `content` is a `sha256sum` line in binary mode, `<sha256> *<file name>\n`, so a buyer saves it next to the download and runs `sha256sum -c`.
   - Tags: `alt` ("Freeside build manifest"), `host` (D18, so a manifest can't be replayed across environments), `title` (title id), `os`, `version`, and `file` with the SHA-256, size and file name. Each appears once.
3. **Verification** (`BuildManifest.Check`): the kind, the BIP340 signature (NBitcoin), the signer equals the developer's bound key **and** that key is what their NIP-05 pin serves right now (`PayoutConfigs.CurrentKeyAsync`), the host, title, OS and version tags, exactly one file, and the content line equal to the file tag.
   - A manifest that fails any of those is **refused** and changes nothing.
   - A valid manifest whose file tag isn't the uploaded bytes (SHA-256 computed by the platform from quarantine after the write grant expired, size, name) **rejects the upload** as a violation and deletes it.
   - A build is **verified only with both** a clean malware scan (#106) and a valid manifest. No manifest within `Uploads:ManifestTimeout` (7 days) of the clean scan rejects the upload.
4. **Publishing:** the signed event and the checksum line are stored with the upload and are published next to the promoted build (#108), so buyers and third parties can check a download offline against the developer's npub.
5. **The platform countersignature** (Ed25519, `project.md` §7) is part of the signed purchase receipt, not this manifest. It says what the platform delivered to whom; the manifest says what the developer published.

## Options considered

| Option | Rejected because |
|---|---|
| minisign | A second key per developer to generate, back up and register, next to the Nostr key they already pin. .NET support is thin: no maintained, audited verifier package |
| Sigstore (cosign, keyless) | Keyless signing needs an online OIDC identity and the Rekor transparency log; offline verification needs a bundle and trust root, and the identity it binds is an email or CI identity, not the one pinned for payouts. The .NET client isn't mature |
| GPG / OpenPGP | Heavy key management and poor UX for small developers; a second identity to pin and rotate |
| Platform-only signature | Proves only that the platform served the bytes. Anyone who can write to our storage and keys can re-sign a swapped build |
| Developer signs and the platform also signs the manifest | The platform's statement belongs in the receipt (decision 5); a second signature on the manifest adds no proof about the developer's bytes |

## Consequences

- No new key and no new crypto library: one developer key for payouts and builds, verified with NBitcoin.
- Developers without a NIP-07 extension sign elsewhere and paste the event. The later CLI uploader signs in CI with the same key or a NIP-46 bunker.
- If a developer's pin is down at upload, the manifest is refused until it's back (fail closed, invariant 15); the upload waits up to 7 days.
- Buyers checking the signature offline need a Nostr-aware tool (for example `nak verify`) and the developer's npub; the checksum check needs only `sha256sum`.
- Rotating the developer's key (a new P4 binding) doesn't invalidate old manifests: each records the npub that signed it, and the ledger records the binding in force.

## Revisit when

- Developers ask for a separate build-signing key (for example, a CI-only key), which would need its own NIP-05 pin or a delegation (NIP-26 is unrecommended; check the state of the art then).
- Sigstore or minisign gain maintained .NET verifiers and a fit with Nostr identities.
