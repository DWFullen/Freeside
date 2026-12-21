# ADR 0007: Thesis and content standards

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-12-21 |
| Overrides | None |
| Sources | `project.md` §0, §0.4, §2 (P3, P10), §5, §6; D5, D15, D17; [`docs/policies/content-standards.md`](../policies/content-standards.md); issue [#6](https://github.com/DWFullen/Freeside/issues/6) |

## Context

- In July 2025 Steam and itch.io removed or hid lawful adult games after card networks' discretionary "brand damage" rules were passed down through processors and acquiring banks (`project.md` §0.1, *Documented*, secondary reporting). The platforms adopted the intermediaries' rules as their own.
- Freeside removes the card network from the sale (P1, P8), but the platform itself remains a chokepoint (`project.md` §0.3): an operator under pressure can delist. Published standards that can only change by a visible process are the control for that.
- Self-serve onboarding with automated curation (`project.md` §5) needs written rules the checks can apply. Issue #6 (D17) asked for a quality bar, any exclusions (legal grounds only), mature and adult tagging tied to the launch holding queue (D5, §0.4), and a change process.
- Some content is unlawful to sell in the US, and some laws impose removal duties on platforms: CSAM reporting (18 U.S.C. § 2258A), the TAKE IT DOWN Act's 48-hour removal of non-consensual intimate images, enforced by the FTC since 2026-05-19 (*Documented*, FTC), and § 2257 records for real-performer explicit content (*Documented*). Age-verification laws apply above a one-third share of harmful-to-minors content (*Free Speech Coalition v. Paxton*, 2025, *Documented*).
- Doug pre-accepts recommendations on D-items that follow best practice (project instructions, 2026-12-21).

## Decision

1. The platform never adopts an intermediary's content rules. What the store carries is set by law and by the published standards in [`docs/policies/content-standards.md`](../policies/content-standards.md). When an intermediary's rules conflict with lawful content, the platform replaces the intermediary, not the content.
2. **Quality bar:** "works as described" (standards §3, Q1–Q9): it runs, it is DRM-free, online features and generative AI are disclosed, the store page is honest, the developer has the rights, it is safe, it is not spam, and it has no tokens, NFTs or real-money wagering. No taste or merit curation.
3. **Exclusions are on legal grounds only** (standards §4, X1–X10), each naming its statute or order. Sexual content involving minors is a bright line covering drawn, animated and AI-generated depictions and characters presented as minors, applied more broadly than the narrowest reading of § 1466A. Obscenity removals need a court finding or written counsel advice, never complaint volume.
4. **Labels and classes:** a required descriptor questionnaire sets the class (General, Mature 17+, Adult 18+). Mature titles are listed behind the D15 self-attestation and a per-title gate. Adult titles are held at launch under ADR 0009 and the `project.md` §0.4 exit criteria; holding is a readiness step, not a rejection.
5. **Adult-share monitoring:** alert at 15%, verified age checks ready at 20%, and switched on in states that require them before the share passes 25%, well under the one-third statutory threshold.
6. **Due process:** every action cites a rule; one appeal to a different human; a twice-yearly transparency report that lists every intermediary request to restrict lawful content and that it was declined.
7. **Owners keep their copies** on delisting (P3). The only withdrawals from owners are where the law or buyer safety forbids further distribution: X1, X2, X3 content and court orders (developer refunds owners), and malware builds (owners keep earlier clean builds). This applies P3 within the law; it does not override it.
8. **Change process:** narrowing changes need an ADR and 30 days' public notice. Changes compelled by law take effect when required, with same-day notice and an ADR within 14 days. Loosening needs an ADR and notice on effect. An intermediary's request is never a reason to change the standards.

## Options considered

| Option | Rejected because |
|---|---|
| Taste or merit curation (an editorial quality bar, as on GOG) | Doesn't scale to self-serve onboarding, and an undefined "quality" rule becomes the discretionary lever that P10 exists to remove |
| No quality bar at all | Broken, mislabeled or malicious uploads hurt buyers and the DRM-free promise; Q1, Q2 and Q6 protect buyers, not taste |
| Exclusions beyond the law (hate content, "offensive" themes) as Steam and itch.io do | Each is a discretionary rule an intermediary or campaign could push on; lawful themes get labels instead (P10). Revisit only by this ADR process |
| Treating obscenity as a review-time judgment | *Miller* depends on community standards; a reviewer can't apply it consistently, and complaint-driven obscenity calls were the mechanism of the 2025 delistings |
| Rejecting adult submissions until listing opens | Turns a readiness step into a de facto ban with no queue to release; ADR 0009 holds them instead |
| Only a statutory age-verification trigger at one third | No margin for catalog growth between daily measurements; 25% leaves room |
| Changing the standards by operator decision | The operator is itself a chokepoint (`project.md` §0.3); public notice plus an ADR makes any change visible and reviewable |

## Consequences

- Onboarding needs: the descriptor questionnaire and class derivation; the Mature gate and Adult holding state; Q7 AI disclosure and Q3 online-features fields; the NCII request form and 48-hour workflow; a § 2257 records check for real-performer explicit content; the adult-share metric with its alerts; rule-cited notices and an appeal flow; the transparency report data.
- The DMCA agent must be registered before launch (`project.md` §6).
- Counsel reviews the standards page before onboarding opens, especially X1, X3, X4, X8 and the adult-share thresholds.
- Adding any exclusion that is not legally required now needs this ADR to be superseded, in public.

## Revisit when

- A new US law or court decision changes what is lawful or what platforms must remove.
- Sales open outside the US (ADR 0003).
- Adult titles open (ADR 0009), to confirm the gate and verified-age-check design.
- The adult share reaches 20%.
