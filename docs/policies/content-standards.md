# Freeside content standards

| Field | Value |
|---|---|
| Version | 1.0 (draft for launch) |
| Effective | When developer onboarding opens |
| Decision | D17, [ADR 0007](../adr/0007-thesis-and-content-standards.md) |
| Changes | Only by public notice plus an ADR (§7) |

This is the source text of the public content standards page. It is written for developers and buyers. It is not legal advice to anyone, and counsel reviews it before onboarding opens.

---

## 1. What these standards are for

Freeside sells lawful DRM-free games. **What the store carries is set by law and by this document, and by nothing else** (`project.md` P10).

- No bank, card network, payment company, custodian, ACH provider, host or other intermediary writes our content rules. If an intermediary's rules conflict with a lawful title that meets these standards, we replace the intermediary, not the title.
- These standards do not judge taste, theme, politics, religion, genre or artistic merit. A game can be violent, disturbing, offensive, political, sexual (see §5 on timing) or bad, and still be sold here.
- What we do check: that a title is what it says it is, works without DRM, is safe to run, is labeled honestly, and is legal to sell in the United States.

## 2. Who these standards apply to

Every title, build, store page, storefront page and piece of media a developer publishes on Freeside. Buyers' own content (reviews and similar, in a later phase) will get separate rules.

## 3. Quality bar: "works as described"

The bar is functional and honest, not curated. Automated checks run every rule they can (`project.md` §5); anything they can't settle goes to a human reviewer.

| # | Rule | How it is checked |
|---|---|---|
| Q1 | **It runs.** Each build installs and launches on every OS it claims, and reaches playable content | Automated launch test in an isolated VM (`project.md` §5); human sample where automation can't run |
| Q2 | **It is DRM-free.** No online activation, no required account, launcher or client, no time bombs. Single-player content works with networking disabled | Offline launch test; developer attestation in the agreement |
| Q3 | **Online features are disclosed.** Multiplayer, mod services or other online features are allowed, but the store page lists them, and the game never requires them to start or to play offline content | Store page field; reports |
| Q4 | **The store page is honest.** Screenshots and video come from the actual game. System requirements, languages, OS support and the content descriptors (§5) are complete and true. Early access or unfinished titles are labeled as such | Completeness check; reports; random human sampling |
| Q5 | **It is the developer's to sell.** The developer owns the game or holds the rights to sell it, including bundled engines, assets, music and fonts | Ownership attestation in the agreement; name and asset collision check; DMCA process (§6.3) |
| Q6 | **It is safe.** No malware, no cryptocurrency mining, no hidden data collection, no code that changes the system beyond what installation needs | Malware scan, file-type allowlist, signed manifest (`project.md` §5, `AGENTS.md` §5.2) |
| Q7 | **Generative AI is disclosed.** If AI-generated content ships in the game or its store page, the store page says so and says what kind (art, voice, text, code, or generated at runtime). Using AI is allowed; hiding it is not | Store page field; reports |
| Q8 | **It is not spam.** No duplicate listings of the same game, no keyword stuffing, no reupload of a free or open-source project without adding real work, no placeholder or empty titles | Collision check; human review of flags |
| Q9 | **No tokens, NFTs or wagering for value.** A title may not require or sell crypto tokens or NFTs, and may not let players stake or win anything with real-world value. Simulated gambling with no cash-out is allowed and tagged | Store page review; reports. Tokens and NFTs are a product non-goal; real-money gambling is excluded on legal grounds (§4) |

A title that fails Q1 to Q4, Q7 or Q8 is sent back with the specific rule and how to fix it. It is not a strike. Q5, Q6 and Q9 failures follow §6.

## 4. What is excluded, and why

Only content that is **unlawful to sell or distribute in the United States** is excluded, or that the law requires a platform to remove. Each exclusion names its legal ground. A category not on this list is allowed.

| # | Excluded | Legal ground | Handling |
|---|---|---|---|
| X1 | **Sexual content involving minors in any form**: real imagery (CSAM), and drawn, animated, 3D or AI-generated depictions of a minor, or a character presented as a minor, in sexual conduct. A stated age, setting or "actually 1,000 years old" note does not change how a character is presented | 18 U.S.C. §§ 2251–2252A (CSAM); § 1466A (obscene visual representations, including drawings and cartoons) | Removed at once and never restored. Reported to NCMEC under 18 U.S.C. § 2258A. Account closed. Evidence preserved as the law requires. This is a bright line: we apply it more broadly than the narrowest reading of § 1466A, because a platform can't run a per-title obscenity trial |
| X2 | **Intimate images of a real, identifiable person published without their consent**, including deepfakes | TAKE IT DOWN Act (FTC enforcement since 2026-05-19); state NCII laws | A valid request is acted on within **48 hours**, including known identical copies. Request form linked from every page footer |
| X3 | **Sexually explicit depictions of real people without age and consent records.** Photographic or filmed explicit content of real performers needs the records 18 U.S.C. § 2257 requires | 18 U.S.C. § 2257 | Held until the developer supplies a compliant custodian-of-records statement. Fully synthetic and illustrated content is not affected |
| X4 | **Content a court has found obscene**, or that counsel advises is obscene under the *Miller* test | 18 U.S.C. §§ 1462, 1465 | Removed only on a court finding or written counsel advice, never on complaint volume alone. Decision and reason published in the transparency report (§6.5) |
| X5 | **Infringing content**: games, assets, music or trademarks the developer has no right to use | Copyright Act; DMCA 17 U.S.C. § 512; Lanham Act | DMCA notice and counter-notice (§6.3) |
| X6 | **Malware** and code that takes control of, damages or spies on a buyer's system | Computer Fraud and Abuse Act, 18 U.S.C. § 1030; state law | Build pulled at once. Owners keep the last clean build (§6.4) |
| X7 | **Real-money gambling**: wagering anything of real-world value, including bitcoin, on an outcome | State gambling laws; UIGEA, 31 U.S.C. §§ 5361–5367 | Rejected at review |
| X8 | **Content targeting a real private person**: true threats, doxxing, or statements a court has found defamatory | 18 U.S.C. § 875; state harassment and defamation law | Removed on a court order or a credible legal notice reviewed by a human |
| X9 | **Sellers or content blocked by sanctions** | OFAC regulations, 31 C.F.R. ch. V | Screened at onboarding (`project.md` §5) |
| X10 | **Anything else a court orders removed** | The order | Complied with; published in the transparency report, unless the order forbids it |

Not excluded, because no law forbids selling it: violence and gore, horror, drug use, crime, war, extremism *as a theme*, slurs and offensive humor, religious and political content, LGBTQ+ content, and sexual content between adults. These are labeled (§5), not banned. Selling adult sexual content waits for the §5.3 exit criteria, which is a readiness step, not an exclusion.

If a new law changes what is lawful, this table changes by the process in §7.

## 5. Labels, mature and adult titles

### 5.1 Content descriptors

Every title answers a required questionnaire. Each answer is **none, mild, strong or explicit**.

| Descriptor | Covers |
|---|---|
| Violence | Combat, injury, death |
| Blood and gore | Depiction of blood, dismemberment, body horror |
| Sexual content | Sexual themes, acts, innuendo |
| Nudity | Partial or full nudity, sexual or not |
| Language | Profanity, slurs |
| Drugs and alcohol | Use, depiction, glorification |
| Simulated gambling | Casino-style mechanics with no real-world value |
| Fear and horror | Jump scares, disturbing imagery, psychological horror |
| Discrimination themes | Depiction of racism, hate or abuse as a subject |
| Self-harm and suicide | Depiction or discussion |
| In-game purchases | Paid content inside the game (none is required for DRM-free play) |
| Generative AI | What kind, per Q7 |

Developers may add an ESRB or IARC rating if they have one. It is shown beside our labels and does not replace them.

### 5.2 Classes

The descriptors set the class. A developer can choose a stricter class than the answers require, never a looser one.

| Class | When | Buyer experience |
|---|---|---|
| **General** | No descriptor above *mild* | Shown everywhere |
| **Mature** (17+) | Any descriptor at *strong*, or non-explicit sexual content or nudity | Listed and searchable. Store page and media sit behind a one-time account-level age attestation plus a per-title gate (D15). Media is blurred in feeds until the buyer has attested |
| **Adult** (18+) | Sexual content or nudity at *explicit*, or sexual content as a primary focus of the game | **Held at launch** (§5.3). Once open: hidden from browse and search unless the buyer has attested and opted in; per-title gate; never in the default "what's new" feed |

"Explicit" means sexual acts or genitals shown in detail, in the game or on its store page. A game with an optional explicit patch is Adult.

### 5.3 The launch holding queue (D5, ADR 0009)

- Adult submissions are **accepted, not rejected**. They go through every other check in this document so they are ready to list. They are not listed.
- The developer is told the title is held, with a link to the exit criteria below, and can withdraw it or revise it to Mature (which a human re-reviews).
- Listing opens when all three are true: (1) the D15 age gate and adult-share monitoring are live; (2) counsel has reviewed age-verification exposure; (3) every adult-title developer has a rail and fee path that don't depend on an intermediary accepting adult content (`project.md` §0.4).
- Listing **does not wait** for Strike, an ACH provider or any other intermediary to accept adult content (P10).
- Review no later than 6 months after launch. Missing that date requires a public notice saying why.
- When listing opens, held titles go live in submission order.

### 5.4 Adult-share monitoring

Several states require age verification for sites where more than one third of the content is sexual material harmful to minors (*Free Speech Coalition v. Paxton*, 2025). Freeside measures the Adult share of listed titles, and of store page media, every day.

| Share | Action |
|---|---|
| 15% | Alert the operator and counsel |
| 20% | Verified age checks must be ready to switch on |
| 25% | Verified age checks are on for Adult titles in every state that requires them, before listing more Adult titles |

Verified age checks will use a method that keeps ID documents off our servers. That method is chosen by ADR when it is needed.

### 5.5 Mislabeling

Under-labeling is the one labeling failure we treat as a violation. Automated checks flag likely mismatches, buyers can report them, and a human decides. A first case is corrected with a notice. Deliberate or repeated under-labeling (three in 12 months) leads to a sales pause and review. Owners keep their copies (P3).

## 6. Enforcement and due process

### 6.1 Notice

Every action against a title or developer cites the rule number in this document, the evidence, and how to fix or appeal it. "Violates our policies" with no rule is never enough.

### 6.2 Appeals

The developer can appeal any decision once, to a human who did not make it, within 30 days. Decisions on X1 are final. An appeal decision is given within 14 days.

### 6.3 Copyright

Freeside registers a DMCA designated agent and runs notice, counter-notice and repeat-infringer processes under 17 U.S.C. § 512 before launch.

### 6.4 What happens to owners

Delisting stops new sales only. Owners keep downloading the builds they bought (P3), with two exceptions where the law or buyer safety forbids further distribution:

- **X1, X2 and X3 content, and court orders (X10):** the affected content is withdrawn from everyone, owners included. Owners are refunded by the developer under the refund rules (`project.md` §4.7), and the platform fee is credited back.
- **Malware (X6):** the affected build is withdrawn. Owners keep every earlier clean build.

### 6.5 Transparency report

Twice a year Freeside publishes the number of titles held, rejected, removed or restored, by rule number and by source (automated check, buyer report, legal notice, court order). It also lists **every request from an intermediary to restrict lawful content, and that it was declined**. Requests that a law forbids us to disclose are counted where the law allows.

## 7. How these standards change

| Change | Requires |
|---|---|
| Anything that narrows what can be sold, adds an exclusion, or tightens a class | An ADR, plus a public notice at least **30 days** before it takes effect, posted on the standards page and its changelog, and sent to every developer |
| A change a new law or court order requires sooner | Takes effect when the law requires. The public notice goes out the same day and the ADR within 14 days, both naming the law or order |
| Loosening a rule, or a clarification that changes nothing for any title | An ADR, and a public notice when it takes effect |
| A request from an intermediary | **Never a reason to change these standards** (P10). The request is logged and published (§6.5) |

Every version of this document stays published, with a changelog entry linking its ADR. Titles already listed are judged against the version in effect when they were listed, unless the change comes from a law or court order.

## Changelog

| Version | Date | Change | ADR |
|---|---|---|---|
| 1.0 | 2026-12-21 | First version | [0007](../adr/0007-thesis-and-content-standards.md) |
