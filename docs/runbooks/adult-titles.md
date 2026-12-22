# Runbook: adult titles (holding queue, adult share, opening)

Owner: operator. Sources: `docs/instructions/project.md` §0.4 (D5), D15, [`content-standards.md`](../policies/content-standards.md), ADR 0007, ADR 0009 (to write).

## Today: held, never rejected

- A developer can classify a title as **Adult**. Listing it puts it in the holding queue (`titles.status = 'Held'`). It is never rejected for being adult (P10).
- While `TitleListing.AdultTitlesOpen` is `false`, held titles are not sold and do not appear anywhere public.
- **Mature** titles are listed, but browse, search and storefronts show them only to viewers who have confirmed they are 18 or older at `/age`. Their product pages send everyone else to `/age` first.
- The age check is self-attestation (D15). No ID documents are collected. A signed-in account stores the time of the confirmation (`users.age_attested_at`); a guest gets an encrypted cookie that lasts a year.

## Adult share

The worker's `AdultShareMonitor` measures, once a day, listed adult titles as a share of all listed titles, in basis points, and logs the counts of listed, listed-adult and held titles.

| Share | Action |
|---|---|
| ≥ 15% | Error log: alert the operator and review the trend |
| ≥ 20% | Error log: verified age checks must be ready to switch on |
| ≥ 25% | Error log: verified age checks must be on before more adult titles are listed |

The one-third threshold in Texas HB 1181 and similar laws is the line these stay below. Until adult titles open, the share is 0. Metrics export comes with #121.

## Opening adult titles (exit criteria, §0.4)

Open only when **all** are true, and record it in ADR 0009:

1. [ ] The age gate (this runbook) and adult-share monitoring are live in production.
2. [ ] Counsel has reviewed age-verification exposure for the states the store sells into.
3. [ ] Every adult-title developer in the holding queue has a working self-custodial primary rail (D14) that doesn't depend on Strike accepting adult merchants, and a fee path (the prepaid pool) that doesn't depend on the ACH provider accepting adult content.

Does **not** wait for Strike (D8) or the ACH provider (D12) to accept adult content.

**Review date:** no later than 6 months after launch. Missing it needs a public notice explaining why.

To open: change `TitleListing.AdultTitlesOpen` to `true` in a reviewed PR that links the ADR, then list held titles whose developers meet criterion 3.
