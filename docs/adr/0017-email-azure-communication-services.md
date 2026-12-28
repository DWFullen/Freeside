# ADR 0017: Transactional email through Azure Communication Services, with managed identity

| Field | Value |
|---|---|
| Status | Accepted |
| Date | 2026-12-28 |
| Overrides | None |
| Sources | [#17](https://github.com/DWFullen/Freeside/issues/17), `project.md` P10, §0.3, D18; `privacy.md`; ADR 0011 (sending domain), ADR 0012 (no secrets in state) |

## Context

Email carries sign-in links, account and security notices, fee and debit notices, refund and takedown notices. It is sent only by outbox handlers in the worker, through `IEmailSender`, so a message goes out if and only if the change behind it committed. Regtest uses Mailpit over SMTP. Azure environments had no provider, so the worker could not start there (`Email:Smtp:Host` is required). Criteria from #17:

- A sending domain with SPF, DKIM and DMARC, on the canonical host `freesidegames.com` (D18).
- Terms that allow the whole lawful catalog, including adult content later (P10).
- Managed-identity authentication preferred, so there is no secret.

Facts the decision rests on:

- **Documented:** Azure Communication Services (ACS) Email accepts Microsoft Entra ID authentication, and Microsoft recommends it over access keys ([authentication](https://learn.microsoft.com/azure/communication-services/concepts/authentication)). The .NET `EmailClient` takes a `TokenCredential`.
- **Documented:** the narrowest documented role for sending is a custom role with `Microsoft.Communication/CommunicationServices/Read`, `Microsoft.Communication/CommunicationServices/Write` and `Microsoft.Communication/EmailServices/write` on the Communication Services resource ([SMTP authentication](https://learn.microsoft.com/azure/communication-services/quickstarts/email/send-email-smtp/smtp-authentication)). The built-in alternative is Communication and Email Service Owner.
- **Documented:** custom domains need a Domain TXT, an SPF TXT and two DKIM CNAMEs ([add custom domains](https://learn.microsoft.com/azure/communication-services/quickstarts/email/add-custom-verified-domains)). Azure-managed domains (`DoNotReply@<guid>.azurecomm.net`) come preconfigured.
- **Documented:** default limits per subscription are 30 emails a minute and 100 an hour on custom domains, raisable on request once the failure rate is under 1%; 5 a minute and 10 an hour on Azure-managed domains, not raisable ([service limits](https://learn.microsoft.com/azure/communication-services/concepts/service-limits)). The three environments share one subscription (#12), so they share these limits.
- **Documented:** pricing is pay-as-you-go, given as $0.00025 an email plus $0.00012 per MB, labelled illustrative ([email pricing](https://learn.microsoft.com/azure/communication-services/concepts/email-pricing)).
- **Documented:** Microsoft's Online Services acceptable use policy bans illegal content, not lawful adult content (`project.md` §0.3). ACS is covered by the same terms as the rest of the Azure hosting, so it adds no new content chokepoint. **Inferred:** a provider that is also the host is no worse a chokepoint than the host itself.
- **Documented:** the ACS REST API takes an `Operation-Id` header, but no page says a repeated ID is deduplicated.

## Decision

1. **Provider:** ACS Email in every Azure environment. SMTP stays for regtest (Mailpit) and as a fallback adapter for any SMTP relay. `Email:Adapter` picks one: `Smtp` (the default) or `Acs`.
2. **Authentication:** the worker's user-assigned managed identity, with the custom role **Freeside Email Sender** (the three actions above) on that environment's Communication Services resource only. The role is defined in `infra/bootstrap`, because the apply identities can't create role definitions, and is added to the roles they may grant. Local (key) auth is off on the resource (`disableLocalAuth`), and Terraform never reads its keys. No email secret exists. `email-smtp-password` stays defined for an SMTP relay, worker only.
3. **Data location:** United States, for both the Email Communication Service and the Communication Services resource (P5).
4. **Domains:** every environment links the Azure-managed domain, so email works on the first apply with no DNS. uat sends from `mail.uat.freesidegames.com` and prod from `freesidegames.com` once each is verified. dev stays on the managed domain. `dev.` and `uat.freesidegames.com` can't be the mail domain because they are CNAMEs to Front Door, and a CNAME can't share its name with the TXT records ACS needs. The custom domain comes up in three operator stages through `EMAIL_DOMAIN_STATE_<ENV>`: unset (records are a Terraform output), `dns-set` (Terraform asks Azure to verify), `verified` (Terraform links the domain, creates the `no-reply` sender with display name "Freeside", and switches `Email:From`).
5. **DMARC:** published by the operator at `_dmarc.freesidegames.com`, covering the subdomains: start at `v=DMARC1; p=quarantine; adkim=s; aspf=s`, move to `p=reject` after two clean weeks. No `rua` reporting address, so no aggregate reports go to a third party.
6. **Sending behavior:** plain text only, engagement tracking off on every domain and every message, HTTP content logging off (bodies carry sign-in links). The adapter returns once ACS accepts the message and doesn't poll delivery status, which would spend the status quota and hold the outbox lease. The SDK makes one attempt; any failure, including a 429 when the quota is used up, goes back to the outbox, which retries with its own backoff (10 attempts, about 85 minutes). Delivery stays at-least-once, as with SMTP. The adapter doesn't set `Operation-Id`, because deduplication on it is undocumented and a rejected repeat would send the message to the Dead queue instead of out.
7. **Before public launch:** request higher sending limits for the prod domain, since 100 an hour shared with uat is too few for real sign-in traffic.

## Options considered

| Option | Rejected because |
|---|---|
| An SMTP relay provider (e.g. a transactional email service) | A password in Key Vault to store and rotate, and a new vendor whose content policy must be checked against P10. Some mainstream senders ban adult content outright. ACS needs neither |
| ACS with a connection string or access key | A long-lived secret, against `AGENTS.md` invariant 8's preference for managed identity and the decision on #10 (local auth off) |
| ACS over SMTP with Entra credentials | SMTP with Entra needs an app registration and a client secret; the managed identity can only use the REST API |
| Built-in Communication and Email Service Owner role | Grants every ACS operation, including reading the access keys. The custom role is the narrowest that Microsoft documents |
| Polling each send to `Succeeded` | Doubles quota use, holds the outbox lease for seconds to minutes, and still says nothing about bounces after acceptance |
| One shared Email Communication Service for all environments | Crosses the environment boundary (`AGENTS.md` §4.2's rule of nothing shared across environments). Separate resources cost nothing extra |

## Consequences

- The worker starts in Azure with email working on the first apply, sending from the Azure-managed domain. dev needs nothing more.
- The operator adds four DNS records per custom domain and a DMARC record, and sets `EMAIL_DOMAIN_STATE_<ENV>` twice (`docs/runbooks/operator-setup-checklist.md`).
- Bootstrap gains one custom role definition. If bootstrap was already applied, it has to be applied once more before the next environment apply.
- **Unconfirmed until the first dev run:** that the custom role is enough for the REST send API with a managed identity (Microsoft documents it for SMTP; community reports say it works for the SDK). If it isn't, the fallback is the built-in Communication and Email Service Owner role, which needs its GUID added to bootstrap's grantable roles and an ADR update.
- Bounces and complaints are not yet fed back. Repeated hard bounces hurt the failure rate that the quota increase depends on. Wiring ACS delivery reports (Event Grid) into the inbox is follow-up work before launch.
- Costs: cents a month at test volumes.

## Revisit when

- Microsoft's terms for ACS start restricting lawful content (P10): replace the provider, not the content.
- Sending volume needs more than the raised quota, or the failure rate stays above 1%.
- ACS documents `Operation-Id` deduplication, which would make sends exactly-once.
