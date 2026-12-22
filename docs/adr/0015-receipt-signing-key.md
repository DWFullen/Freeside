# ADR 0015: Receipts are signed with an ECDSA P-256 key held in Key Vault

| Field | Value |
|---|---|
| Status | Accepted (2026-12-22, under Doug's standing acceptance of recommendations that follow best practice) |
| Date | 2026-12-22 |
| Overrides | None. Changes `project.md` §7, which named Ed25519 |
| Sources | `AGENTS.md` §2 (invariant 8), §7.3; `project.md` §7; decision issue [#15](https://github.com/DWFullen/Freeside/issues/15); [Key Vault key types and algorithms](https://learn.microsoft.com/azure/key-vault/keys/about-keys-details); [Managed HSM key types](https://learn.microsoft.com/azure/key-vault/managed-hsm/about-keys-details); RFC 7515 (JWS), RFC 7517 (JWK), RFC 7518 (ES256), RFC 7638 (JWK thumbprint) |

## Context

- `project.md` §7 promised receipts signed with an Ed25519 key, so buyers can prove ownership even if the platform goes away.
- Key Vault and Managed HSM offer RSA and EC keys on P-256, P-384, P-521 and secp256k1, and sign with ES256/ES384/ES512/ES256K or RSA algorithms. Neither lists Ed25519 or EdDSA (*Documented*, Microsoft key-type tables, checked 2026-12-22).
- Ed25519 would therefore mean keeping the private key as a Key Vault **secret** and loading it into the web or worker process to sign. A compromise of that process would then leak the key, and anyone holding it could mint receipts forever. Invariant 8 keeps secrets in Key Vault; it doesn't forbid this, but the key would leave the vault.
- A receipt only has to be verifiable offline with common tools. Every JOSE library, browser WebCrypto and OpenSSL verify ES256.

## Decision

1. **Algorithm:** ECDSA on **P-256 with SHA-256 (ES256)**.
2. **Custody:** an **EC-HSM** key in the production Key Vault (Premium tier), created by Terraform, not exportable. The worker signs through the Key Vault `sign` operation with its managed identity (`ManagedIdentityCredential`, no developer fallback). The private key never reaches the app. Configured by `Receipts:Adapter=KeyVault` and `Receipts:KeyVaultKeyId`, `PLACEHOLDER(receipt-signing-key)`. Regtest uses an in-memory key (`Receipts:Adapter=Fake`).
3. **Format:** each receipt's payload (fixed JSON, written in the payment's transaction) is signed as a **compact JWS** with header `{"alg":"ES256","kid":<thumbprint>,"typ":"freeside-receipt+jws"}`. `kid` is the key's RFC 7638 thumbprint, which doesn't name the vault.
4. **When:** the payload is issued with the entitlement (§4.5 step 4). A worker pass signs new receipts shortly after commit, so a Key Vault outage delays signatures but never a sale. Signing is once only, enforced by a database trigger; the payload never changes.
5. **Publication:** every key that has ever signed is kept in an insert-only `receipt_keys` table and published as a JWK Set at `/.well-known/freeside-receipt-keys.json`. Each library export carries the same set, so it verifies with nothing from Freeside. When the production key is created, its thumbprint is also committed to this repository and announced, so a later key swap is visible.
6. **Rotation:** a new key version gets a new thumbprint and is added; old keys stay listed so old receipts keep verifying.

## Options considered

| Option | Rejected because |
|---|---|
| A. Ed25519 as a Key Vault secret, signed in app memory | The key leaves the vault and lives in an internet-facing process; a leak lets anyone mint receipts. The gain (shorter signatures) doesn't matter for receipts |
| C. Managed HSM | Doesn't offer Ed25519 either (*Documented*), and costs far more than a Premium vault key for one signing key |
| Sign inside the payment transaction | Ties every sale to Key Vault's availability and puts a network call inside a database transaction |

## Consequences

- Terraform (#38/#39 area) must create the EC-HSM P-256 key and grant the worker identity `sign` and `get` on it only. This needs Doug's go-ahead to apply, like any deploy.
- `project.md` §7 now refers to this ADR instead of Ed25519.
- Receipts signed before the worker's first pass show as pending in exports.

## Revisit when

Key Vault or Managed HSM adds Ed25519, or receipts need to be verified by something that can't do P-256.
