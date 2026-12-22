# What you own when you buy on Freeside

| Field | Value |
|---|---|
| Version | 1.0 (draft for launch) |
| Effective | When the store opens |
| Source | `project.md` §7, P3 |
| Changes | Only by public notice plus an ADR, and never to take away what you already bought |

This is the source text of the public ownership page. Counsel reviews it before launch. It is not legal advice.

---

## 1. A purchase is yours to keep

When you buy a game on Freeside, you get a **permanent right to download it and keep the files**. The games are DRM-free:

- No account, launcher, client or network connection is needed to install or run them.
- No online activation, and nothing phones home.
- You can back the installers up, move them between your own computers, and reinstall them years from now.

## 2. What can't take it away

These stop **new sales** of a title only. They never remove it from the library of anyone who already bought it:

- the developer delisting the title, pausing their storefront or closing their account;
- the developer owing Freeside fees;
- Freeside delisting a title under its content standards;
- a payment company, bank, host or any other intermediary changing its rules.

The developer agreement gives Freeside a perpetual right to keep delivering every purchased build to its existing owners. The only exceptions are where the law or your safety forbids further distribution, as the content standards (§6.4) set out:

- **Illegal content, or a court order:** the affected content is withdrawn from everyone, owners included, and the developer refunds owners under the refund rules.
- **Malware:** the affected build is withdrawn. You keep every earlier clean build.

## 3. Which builds you can download

- Freeside keeps the current build of every title and **every build an owner has downloaded**. Published builds are never overwritten: each one has a fixed checksum and a signed manifest, so you can check the file you have is the file that was published.
- A developer can withdraw an old build only if it isn't the current one and nobody has downloaded it. Withdrawn builds can be restored for 30 days.
- Your library shows every version you can download, for every operating system, with its checksum and changelog.

## 4. Proof that you bought it

- Every purchase gets a **receipt signed by Freeside** (ES256). The public keys are published at `/.well-known/freeside-receipt-keys.json`, so anyone can check a receipt without asking us.
- You can export your whole library, with its receipts, as a JSON file from your library page at any time. Keep it: it proves what you own even if Freeside is gone.
- Bought as a guest? Your library code is your proof. Keep it safe, or attach it to an account.

## 5. If Freeside ever shuts down

We will give **at least 90 days' notice**, and downloads stay open for all of those 90 days, so every owner can download every build they own. During that time we will also publish how to verify the signed receipts and manifests independently.

## 6. Refunds

You can ask for a refund within 30 days of purchase, even if you downloaded and played the game (some developers offer longer). The developer sends the refund from their own wallet to a destination you give. Once the refund is confirmed, that title leaves your library, though the files you already downloaded stay on your computer. Repeated refunds can lose automatic eligibility, as the buyer terms explain.
