# Freeside

A DRM-free marketplace for games and other digital goods, paid in bitcoin. Buyers pay developers directly: no card network, processor or acquirer sits in a sale, so no payment intermediary decides which lawful games can be sold. Operated by Sprawl (legal entity name pending, D19).

**Status:** Phase 0 in progress ([`docs/plans/phase-0.md`](docs/plans/phase-0.md)). The solution skeleton builds and tests; there are no product features yet.

## Where things are

| Path | Contents | Precedence |
|---|---|---|
| [`docs/adr/`](docs/adr/) | Architecture decision records, including any approved override of an `AGENTS.md` §2 invariant | 1 (highest) |
| [`docs/instructions/project.md`](docs/instructions/project.md) | Freeside product, payments, legal and platform decisions | 2 |
| `docs/instructions/<topic>.md` | Deeper topic files. `payments.md` covers payout signing and failover (D16) | 3 |
| [`AGENTS.md`](AGENTS.md) | Baseline engineering rules for Bitcoin-accepting digital-goods apps | 4 |
| [`CLAUDE.md`](CLAUDE.md) | Loads `AGENTS.md` and `project.md` into every Claude Code session | — |
| [`tools/claude-cloud/setup.sh`](tools/claude-cloud/setup.sh) | Reviewed copy of the claude.ai/code cloud environment setup script | — |
| [`docs/policies/`](docs/policies/) | Published policies, such as the [content standards](docs/policies/content-standards.md) | — |
| [`docs/plans/`](docs/plans/) | Phase plans and the list of placeholders still to be supplied | — |
| `src/` | `Freeside.Core` (domain: money types, ledger entries; no infrastructure dependencies), `Freeside.Infrastructure` (EF Core on PostgreSQL, migrations), `Freeside.Web` (ASP.NET Core, Razor Pages), `Freeside.Worker` (background jobs) | — |
| `tests/` | xUnit v3 test projects, one per `src/` project (`Freeside.Infrastructure.Tests` and `Freeside.Web.Tests` need Docker), plus `Freeside.Regtest.Tests` (needs the regtest stack) | — |
| [`tools/regtest/`](tools/regtest/) | Docker compose regtest stack: BTCPay Server, bitcoind, NBXplorer, Postgres, Mailpit, a SOCKS5 proxy | — |

More specific layers override less specific ones. **Nothing overrides an `AGENTS.md` §2 or `project.md` §2 invariant except an accepted ADR that states the risk accepted.**

## Stack

| Concern | Choice | Source |
|---|---|---|
| App | ASP.NET Core on .NET 10 (LTS), Razor Pages, EF Core | `project.md` §8. .NET 10 pinned in [`global.json`](global.json) |
| Data | PostgreSQL 18, `bigint` money columns, append-only ledger | `project.md` §8, `AGENTS.md` §2, [#13](https://github.com/DWFullen/Freeside/issues/13) |
| Payments | Strike (default primary rail), BTCPay Server (xpub backups, platform fallback store), LUD-21 Lightning Address | `project.md` §4 |
| Hosting | Azure Container Apps (`web`, `worker`), Cloudflare R2 for artifacts | `project.md` §8, ADR 0004 |
| IaC / CI | Terraform with Azure Verified Modules, GitHub Actions with OIDC | `project.md` §8, [ADR 0012](docs/adr/0012-terraform-avm-state-backend.md) |
| Networks | regtest (local/CI) → signet (dev/UAT) → mainnet (prod only) | `AGENTS.md` §4.2, `project.md` §8.1 |

## Build and test

Needs the .NET SDK pinned in [`global.json`](global.json) (10.0.405, any later 10.0.4xx patch). These are the exact commands CI runs ([`.github/workflows/ci.yml`](.github/workflows/ci.yml)):

```sh
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet tool restore
dotnet ef migrations has-pending-model-changes --project src/Freeside.Infrastructure --configuration Release --no-build
dotnet test --no-build -c Release --filter-not-trait "Category=Regtest"
```

- **The filter** leaves out the tests that need the regtest stack (below).
- **`Freeside.Infrastructure.Tests` and `Freeside.Web.Tests` need Docker.** Testcontainers starts the same Postgres (and, for the account tests, Mailpit) images as the regtest stack. Without Docker those tests fail rather than skip.
- **The passkey test needs Chromium for Playwright.** CI runs `pwsh tests/Freeside.Web.Tests/bin/Release/net10.0/playwright.ps1 install --with-deps chromium` after the build. Locally, run the same, or point `PLAYWRIGHT_CHROMIUM_EXECUTABLE` at a Chromium you have (in claude.ai/code sessions: `/opt/pw-browsers/chromium`).
- **`dotnet tool restore`** installs the pinned `dotnet-ef` from [`.config/dotnet-tools.json`](.config/dotnet-tools.json).

- **Warnings are errors.** That includes the analyzers and the `.editorconfig` code-style and naming rules ([`Directory.Build.props`](Directory.Build.props)).
- **Tests run on Microsoft.Testing.Platform** (xUnit v3), selected in `global.json`.
- **Package versions live only in [`Directory.Packages.props`](Directory.Packages.props).** Every project commits a `packages.lock.json`. After adding or changing a package, refresh the lock files with `dotnet restore --force-evaluate` and commit them. `--locked-mode` fails if they are stale.

### Run locally

```sh
dotnet run --project src/Freeside.Web      # http://localhost:5080, health check at /healthz
dotnet run --project src/Freeside.Worker
```

The launch profiles set `Bitcoin__Network=regtest` and point `Database` at the regtest stack's app database, so start that first:

```sh
make regtest-up         # the stack, including the app's Postgres (below)
make regtest-migrate    # apply the migrations
```

**`Bitcoin:Network` has no default** (`AGENTS.md` §2, invariant 4). Both hosts refuse to start if it is missing, or if it isn't exactly one of `regtest`, `signet`, `testnet4`, `mainnet`. They also refuse to start if a fake service (a stand-in listed in [`docs/plans/placeholders.md`](docs/plans/placeholders.md)) is registered on any network other than `regtest`.

### Accounts and sign-in

No passwords. An account is an internal ID with one or more ways to sign in (`project.md` §3.3). Pages are under `/account`.

- **Email link** (`/account/login`): one link works once, for 15 minutes. Only its SHA-256 is stored (`login_links`). The link is sent through the outbox, encrypted with Data Protection, so the outbox never holds a usable token or a readable address.
  - Opening the link (GET) shows a button; pressing it (POST) uses the link up. Mail scanners that follow links can't spend it.
  - Every valid address gets the same response. A link to an address with no account creates the account when it's used.
  - Limits: `Auth:LoginLinks:PerEmailLimit` links per address per `PerEmailWindow` (3 per 15 minutes; past it, nothing is sent and nothing is said), and `Auth:RateLimit` sign-in POSTs per client IP (20 per 10 minutes, in memory per instance).
- **Passkeys**: ASP.NET Core Identity's built-in WebAuthn, discoverable credentials with user verification. Added on `/account` after signing in; signing in with one needs no email. [`passkeys.js`](src/Freeside.Web/wwwroot/js/passkeys.js) only carries data between the server and the browser.
- **Managing sign-in** (#82, `/account`):
  - Add or replace an email through a confirmation link. The link works only for the account that asked, signed in, and an address another account uses is refused.
  - Remove the email once a passkey exists. Developers keep theirs, because their notices go there.
  - Remove a passkey while another way in remains.
  - An account with a single authenticator sees a prompt on every page to add a second.
  - Passkey sign-ins and every change are emailed to the account's address (`AccountNotices`): what happened and when, with no IP or device.
- **Deleting an account** (#127, `AccountDeletion`, `/account/delete`). The buyer confirms with a passkey step-up, or, with no passkey, a link emailed to them (30 minutes, void once the account changes), then types a phrase. Their email, every way to sign in, login links, age attestation and refund destinations go; the account row stays as a locked `deleted-<id>` because orders, entitlements and the ledger refer to its ID. One `account.deleted` ledger row is added. Developer accounts and accounts with a refund in progress are refused. A daily `PrivacyRetention` pass deletes used or expired login links after a day and clears refund destinations 180 days after a refund ends. The data map, retention schedule and deletion path are in [`docs/instructions/privacy.md`](docs/instructions/privacy.md); the public notice is `/policies/privacy`.
- **Settings** (validated at startup, no fallbacks):
  - `Auth:PublicOrigin`: the site's origin. Links are built from it, never from the request's Host header, and it's the only origin passkeys accept.
  - `Auth:Passkeys:ServerDomain`: the WebAuthn RP ID. It can never change without orphaning every passkey, like the Lightning Login host ([#7](https://github.com/DWFullen/Freeside/issues/7)).
  - Regtest uses `http://localhost:5080` and `localhost` (the launch profile sets them). Every other network needs an https origin that isn't localhost. Production is `https://freesidegames.com` with the RP ID `freesidegames.com` ([`appsettings.Production.json`](src/Freeside.Web/appsettings.Production.json), D18, ADR 0011). Dev and UAT get their own hosts when PR 8c sets them.
- **Email** (Worker only, `Email:Adapter`, `Email:From`). `Smtp` (the default, `Email:Smtp:*`): SMTP with STARTTLS; regtest sends to Mailpit in the stack (UI at http://127.0.0.1:8025), and other networks require TLS. `Acs` (`Email:Acs:Endpoint`, `Email:Acs:ManagedIdentityClientId`): Azure Communication Services with the worker's managed identity, no secret, set by Terraform in every Azure environment ([ADR 0017](docs/adr/0017-email-azure-communication-services.md)). It sends plain text with tracking off, makes one attempt, and leaves retries (a 429 from the quota included) to the outbox. Azure environments send from the Azure-managed domain until their own (`freesidegames.com` in prod) is verified; with ACS, the display name comes from the domain's sender in Azure, not `Email:From`.
- **Hardening:** a strict CSP (`script-src 'self'`, no inline script), `Referrer-Policy: no-referrer`, `nosniff`, `frame-ancestors 'none'`, HSTS outside Development. Every cookie is `__Host-`, Secure and HttpOnly; every POST needs an antiforgery token.
  - Secure cookies need the request to count as HTTPS. Behind the TLS-terminating ingress, set `Http:TrustForwardedHeaders=true` (PR 8c). On regtest only, `http://localhost` counts, as browsers treat it as a secure context.
- **Data Protection keys** (cookies, antiforgery, the outbox email) live in Postgres (`data_protection_keys`), shared by Web and Worker. On every network but regtest the hosts refuse to start without `DataProtection:KeyVaultKeyId`, the Key Vault key that wraps them (PR 8b creates it).

### Money and the ledger

- **No binary floating point in `Freeside.Core` or `Freeside.Infrastructure`** (`AGENTS.md` §2, invariant 5). Amounts use `Sats`, `MilliSats` and `Money` (fiat minor units), all `long`. Exchange rates are decimal strings. Conversions use exact integer arithmetic and a named `RoundingRule`.
- **Two checks enforce it:**
  - the banned-API analyzer ([`src/BannedSymbols.txt`](src/BannedSymbols.txt)) rejects floating-point members and APIs that return doubles, at build time;
  - [`FloatingPointBanTests`](tests/Freeside.Core.Tests/FloatingPointBanTests.cs) catches `double`/`float` declarations, casts and literals like `19.99`, which the analyzer can't see.
- **The ledger (`ledger_entries`) is append-only in the database** (invariant 7):
  - the app role holds only `SELECT` and `INSERT`;
  - triggers reject `UPDATE`, `DELETE` and `TRUNCATE`, even for the table owner.
- **Amounts are never negative.** The entry type says whether an entry is a credit or a debit, and balances are always derived from the entries.

### Container images

`docker build --target web .`, `docker build --target worker .` and `docker build tools/images/tor` (the Tor client sidecar). `tools/images/smoke-test.sh <web> <worker> <tor>` runs the same checks as CI: non-root users, `migrate` against a throwaway Postgres, `/healthz` on regtest, and Tor's SOCKS listener on 127.0.0.1:9050 only.

### Metrics and alerts

Both hosts export OpenTelemetry metrics to Application Insights when `APPLICATIONINSIGHTS_CONNECTION_STRING` is set, signed in with the app's managed identity (`AZURE_CLIENT_ID`); locally nothing is exported. Payment metrics live in [`PaymentMetrics`](src/Freeside.Infrastructure/Observability/PaymentMetrics.cs) (#121, `AGENTS.md` §7.5):

| Metric | Tags | Alert (`infra/modules/platform/alerts.tf`) |
|---|---|---|
| `freeside.invoices.created`, `freeside.invoices.state_changes` | rail, state | |
| `freeside.payment.to_entitlement` (ms, from first seen to Paid) | rail | |
| `freeside.webhooks.rejected` | source, reason | more than 5 in 15 min |
| `freeside.queue.lag` (ms before the first attempt), `freeside.queue.dead` | queue | lag over 5 min; any Dead row |
| `freeside.rail.breaker.open` (gauge), `freeside.rail.breaker.opened` | rail | any opening |
| `freeside.btcpay.synchronized`, `.sync_height`, `.chain_height` (gauges) | | not synchronized for 30 min |
| `freeside.downloads.started`, `freeside.downloads.bytes` (egress upper bound) | | |
| `freeside.reconciliation.drift`, `freeside.reconciliation.caught` | kind, rail | any drift; more than 3 caught in an hour |

- **Tags never carry** an invoice, store, order, address, amount or host.
- **HttpClient metrics are not exported,** because their `server.address` tag would carry the BTCPay onion host. ASP.NET Core, Kestrel, rate-limiting and runtime meters are.
- **Logs** are JSON lines on the console, the only log provider (`AddFreesideLogging`). Container Apps ships them to Log Analytics, where they're kept 30 days (`infra/modules/platform/monitoring.tf`). Every message, state value, scope and exception goes through [`LogRedactor`](src/Freeside.Infrastructure/Observability/LogRedactor.cs) first (#122). It strips xpubs and descriptors, secrets, tokens and signed URLs, emails, IPs, onion hosts, npubs, addresses, txids and other 64-hex values, and Lightning invoices. Log builds by ID, not hash.
- **One correlation ID per sale:** checkout mints `checkout-…` on the order. It rides in the BTCPay invoice metadata, back on the webhook into the inbox row, on every ledger entry for the invoice, order and entitlement, and on each download row. Logs carry it as the `CorrelationId` scope.

### Database and migrations

- **Roles:** before the first migration, a database admin runs [`bootstrap-roles.sql`](src/Freeside.Infrastructure/Database/bootstrap-roles.sql) once. It creates the group roles `freeside_migrator` (applies migrations, owns the tables), `freeside_app` (what the hosts run as) and `freeside_queue_cleanup` (owns the queue cleanup function; nobody logs in as it). Login roles are made members of these groups.
- **Adding a migration:** `dotnet ef migrations add <Name> --project src/Freeside.Infrastructure --output-dir Migrations`. The hosts never apply migrations at startup. Apply them with `dotnet ef database update --project src/Freeside.Infrastructure --connection "<migrator connection string>"`, or with the worker's `migrate` command: `dotnet run --project src/Freeside.Worker -- migrate`. In Azure that command runs as the migrate job under the migrator identity, which also creates the app identities' Entra roles and their `freeside_app` memberships (`docs/runbooks/azure-first-deploy.md` step 9). The worker's `check-restore` command is the restore drill's check: it compares the live database with a restored copy (`RestoreCheck:RestoredHost`) by counts and a ledger hash ([`docs/runbooks/restore-drills.md`](docs/runbooks/restore-drills.md), #124).
- **Authentication** (`Database:Authentication`, no default):
  - `Password` is allowed only when `Bitcoin:Network` is `regtest`.
  - Everywhere else it's `EntraManagedIdentity`: a managed identity's token instead of a password, over TLS.
  - Startup refuses anything else.
- **Both hosts require `Database` settings**, and never connect at startup.

### Background work: jobs, inbox and outbox

Three Postgres tables hold the work the Worker does in the background. No message broker (`AGENTS.md` §1).

| Queue | Written with | Handled by | Used for |
|---|---|---|---|
| `jobs` | `IJobScheduler.ScheduleAsync` (optional run-after time and dedupe key) | `IJobHandler`, by job type | Reconciliation, debits, anything scheduled |
| `inbox_messages` | `IInbox.AcceptAsync`: stores the verified raw body and returns `false` for a duplicate `(source, dedupe key)` | `IInboxHandler`, by source | Webhooks: persist, acknowledge, then process (`AGENTS.md` §4.6) |
| `outbox_messages` | `IOutbox.Add` inside `IUnitOfWork.ExecuteAsync`, so it commits or rolls back with the change that caused it | `IOutboxHandler`, by message type | Emails and other side effects of a state change |

- **Delivery is at least once.** A handler can run again after a crash or an expired lease, so every handler must be idempotent.
- **Claims** use `FOR UPDATE SKIP LOCKED` and a lease (`WorkQueues:Lease`, 5 minutes). A handler must finish within it. A worker claims only the types it has handlers for.
- **Failures** retry with exponential backoff and jitter, then go to `Dead` after `WorkQueues:MaxAttempts` (10) and are logged at Error for review. An operator can retry a Dead row from `/operator` within 90 days (#248).
- **Settings** (`WorkQueues`, validated at startup): `PollInterval`, `BatchSize`, `Lease`, `MaxAttempts`, `BackoffBase`, `BackoffCap`, `Concurrency`.
- **Retention** (#135). The worker calls `queue_cleanup(batch)` every hour, 1,000 rows a call, until a call changes nothing. The function runs as `freeside_queue_cleanup`, the only role with `DELETE` on these tables; the app can call it but can't delete. The schedule is fixed in the function, and `Pending` or `Running` rows are never touched:

  | Table | `Succeeded` | `Dead` |
  |---|---|---|
  | `jobs` without a dedupe key | deleted after 30 days | deleted after 90 days |
  | `jobs` with a dedupe key | body and error cleared after 30 days, row deleted after 400 | body cleared after 90 days, row deleted after 400 |
  | `outbox_messages` | deleted after 7 days | deleted after 90 days |
  | `inbox_messages` | raw body cleared after 35 days, row deleted after 400 | body cleared after 90 days, row deleted after 400 |

  Keeping the dedupe key for 400 days means a late replay of a webhook or a job is still a duplicate. 35 days covers a monthly reconciliation with room to spare. `Dead` rows raise an alert (see Metrics) and stay 90 days for review. Payment history itself is in the append-only ledger, which cleanup never touches.

### Payments

Buyers pay developers directly (`project.md` §4.2, P1). The code in [`src/Freeside.Core/Payments`](src/Freeside.Core/Payments) decides how:

- **Rails** (`IPaymentRail`) create invoices and report their state. The rail is the only source of payment state: webhooks only trigger a re-fetch (`AGENTS.md` §2, invariant 2).
- **`PaymentStateMachine`** maps a re-fetched invoice to the order's payment state (`AGENTS.md` §4.4). It never throws. A move it doesn't expect, such as `Paid` → `Invalid` after a reorg, is applied and sent to manual review (invariant 15).
- **`RailSelector`** picks the developer's first healthy rail per layer (on-chain, Lightning), and offers on-chain only from $10. `RailHealth` keeps a circuit breaker per rail; `Payments:Rails:<id>:Disabled` is the kill switch (in Azure, the GitHub variable `DISABLED_RAILS_<ENV>`, applied by Terraform). Runbooks for outages, restores and compromises are in [`docs/runbooks`](docs/runbooks/README.md).
- **The BTCPay rail** (on-chain) is configured under `Btcpay`. Without `Btcpay:BaseUrl` it is held off, and the other rails keep selling.
  - BTCPay sends webhooks to `POST /webhooks/btcpay/{storeId}`. The Web host checks the signature with that store's `Btcpay:Stores` secret, stores the event in the inbox, and the Worker re-fetches the invoice before anything changes.
  - At startup both hosts check the network and settlement policy of each configured store, and refuse to start on a mismatch.
  - Its API key needs only: create and view invoices, manage invoice status (`btcpay.store.canmanageinvoicestatus`, BTCPay 2.4.5+, for cancel), and view store settings. It doesn't need modify invoices. Never give it `CanModifyStoreSettings`, which can change a store's xpub (`project.md` P4).
  - To use the regtest stack's BTCPay locally:
    1. In the BTCPay UI (http://127.0.0.1:49392), create a store with a watch-only xpub, an API key with those permissions, and a webhook to `http://host.docker.internal:5080/webhooks/btcpay/<store id>`.
    2. Set the settings once for both hosts; Web and Worker share a user-secrets ID:

       ```sh
       dotnet user-secrets set Btcpay:BaseUrl http://127.0.0.1:49392 --project src/Freeside.Web
       dotnet user-secrets set Btcpay:ApiKey <key> --project src/Freeside.Web
       dotnet user-secrets set Btcpay:Stores:0:StoreId <store id> --project src/Freeside.Web
       dotnet user-secrets set Btcpay:Stores:0:WebhookSecret <secret> --project src/Freeside.Web
       ```

    3. Run the Web host with `--urls http://0.0.0.0:5080`, so BTCPay's container can reach it. The regtest tests do all of this themselves.
- **Developer on-chain payout keys** (#83, [`src/Freeside.Infrastructure/Payouts`](src/Freeside.Infrastructure/Payouts)). A developer pastes an account xpub, zpub or descriptor at `/developer/payouts/onchain`.
  - `OnchainPayoutKey` accepts only native SegWit (`wpkh`, zpub) and Taproot (`tr`) single-key wallets, on the receive chain `/0/*` (or `/<0;1>/*`). It refuses single addresses (P6), private keys and seed words (without repeating them), keys for the other network (invariant 4), and other script types. It shows the first 10 receive addresses to check against the wallet.
  - Submitting queues a job; the **worker** creates a watch-only, on-chain-only BTCPay store for the key with `Btcpay:ProvisioningApiKey`, and records it in `onchain_payout_stores` (insert-only, key encrypted with Data Protection) only after BTCPay's own address preview matches. A store's key is set once; a new key gets a new store (ADR 0013, amended).
  - The provisioning key holds only `btcpay.store.canmodifystoresettings`, belongs to the same BTCPay user as `Btcpay:ApiKey`, and is set on the worker only: the Web host refuses to start with it. The two hosts share user secrets, so locally pass it to the Worker alone as the environment variable `Btcpay__ProvisioningApiKey`.
- **Signed payout configs** (#87, ADR 0010, [`payments.md`](docs/instructions/payments.md), [`src/Freeside.Infrastructure/Payouts/Signed`](src/Freeside.Infrastructure/Payouts/Signed)). Every rail, account and priority a developer is paid through is a JSON payload signed with their Nostr key. The key is pinned by NIP-05 on the developer's own HTTPS host, fetched live (cached in memory only). The commitment, a kind 8811 Nostr event carrying only the payload's salted hash, must reach at least 2 relays before the config is accepted.
  - Configs (`payout_configs`) and bindings (`payout_bindings`) are insert-only; the payload is encrypted with Data Protection. A change must be the next `seq`, name the current event, and wait 72 hours (`not_before`, inside the signature).
  - Checkout re-checks the signature, hash, host, network, developer, binding, live pin and freeze before every sale. Any failure refuses that developer's sale, with no failover, plus a ledger row and a Critical log.
  - The worker watches the relays (`Payouts:Signed:WatchEvery`) and freezes a developer whose key signed a config the platform doesn't have, and republishes every chain daily. `/.well-known/freeside/payout-configs/{developerId}` shows the public chain, never a payload.
  - Settings are under `Payouts:Signed`: `Host` (the canonical host, `freesidegames.com` in production), `RelayAdapter` (`WebSocket` with `Relays`, placeholder `nostr-relays`, or `Fake` on regtest). With no relays configured, configs can't be accepted.
- **Lightning backup rail, LUD-21** (#93, [`src/Freeside.Infrastructure/Payments/Lnurl`](src/Freeside.Infrastructure/Payments/Lnurl)). Invoices come from the developer's Lightning Address (LUD-16/06) and are paid straight to their provider. Before an invoice is shown it must have the exact amount, the LNURL metadata's description hash, a valid signature on the configured network, and a LUD-21 `verify` URL.
  - It is **settled** only when `verify` returns a preimage whose SHA-256 is the payment hash. "Settled" without that proof, or a `verify` answer about another invoice, sends the payment to review. LNURL has no webhooks, so the worker polls open invoices every `Lnurl:PollInterval` and queues changes in the inbox, which re-fetches before acting.
  - Provider calls go only to public IP addresses over https, with no redirects or proxy, a 5 s timeout and a 64 KiB response cap (SSRF guard). A provider that fails rejects only its own developer's account. `Lnurl:AllowLoopback=true` lets tests use `name@127.0.0.1:port` over http; never set it outside regtest.
- **Failover** (#95, `CheckoutRails`). Checkout tries each developer's rails in their order. A rail outage opens its breaker for everyone; a rejected account turns the rail off for that developer only. Breakers and account rejections are shared by every process through Postgres and survive restarts (#137, `SharedRailHealth`, synced every 2 seconds). Each shared breaker switch (`rail.breaker`, one row however many replicas saw it) and each route switch (`rail.route`) is a ledger row, and the developer is emailed when their checkout moves (at most hourly per rail and direction).
- **Checkout** (#91, `/checkout/{developer}/{title}`, then `/checkout/pay`). One QR for both rails (unified BIP21, drawn as inline SVG with QRCoder), a wallet link, WebLN when the browser has a wallet, and live status from `/checkout/status`, which only reads the database. The order ID is kept in an encrypted cookie scoped to `/checkout`, never in a URL. A guest gets a claim code, shown once and stored only as its hash.
  - Checkout needs a rate source and a payout-plan source. Without them checkout is refused. `Payments:PayoutPlanAdapter=Signed` uses signed payout configs (below); `Fake` is a regtest stand-in.
  - **Rates** (#14, #90). `Payments:RateAdapter=Exchanges` locks every order at Kraken's last BTC/USD trade, checked against Coinbase's (`Payments:Rates`). If they differ by more than 2%, or Kraken is down, checkout is refused and a Critical line is logged. There is no fallback source. If only Coinbase is down, the order records the rate as unchecked. A rate is reused for 30 seconds. Every rail's invoice is in sats at that one rate, so rails never quote against each other. `Payments:RateAdapter=Fake` is a fixed regtest rate.
  - **Free titles** (#90). "Add to library" on a free title's page creates an entitlement with no order, payment or fee, plus a ledger row. Claiming again does nothing new. An account gets 20 free claims a day (`Payments:FreeClaimsPerDay`). A guest gets a claim code, and this browser remembers it.
- **Library** (#100, `/library`). Every title the buyer holds an entitlement to, with its installers per OS and version and their SHA-256. Delisting, a paused or closed developer, or unpaid fees never remove anything (P3). Frozen copies show as frozen; revoked ones are left out. Guests open theirs with a claim code, kept in this browser only as its hash.
- **Downloads** (#101). The library's Download button checks the entitlement and redirects to a URL for that one file, which expires in 5 minutes and serves Range requests so downloads resume. Frozen copies get no URL. Each URL is logged in the insert-only `downloads` table, and an entitlement gets at most 30 an hour. `Artifacts:Adapter=R2` presigns GETs on Cloudflare R2 (ADR 0004). On regtest, `Artifacts:Adapter=Fake` serves files from `Artifacts:FakeRoot` at `/artifacts/fake/{token}` instead.
- **Fee accounts** (#109, `FeeAccount`, `FeeAccounts`). Each developer's platform fees are ledger rows (subject `fee-account`, USD cents, never negative): sale fees accrued on settlement, holds, credits back on refunds, listing fees, pool top-ups, and ACH debits started, settled or returned. The balance is always replayed from those rows, never stored. A positive balance is the prepaid pool; a negative one is owed. The fee is `Fees:RevenueShareBps` (1200) of the sale's USD value, rounded down to the cent, and is locked onto the order.
- **Payments to the platform** (#110, `PlatformPayments`, `/developer/fees`). A developer pays the $100 listing fee per title in bitcoin into the platform's own accounts: `Platform:Payments:OnchainStoreId` (the platform's BTCPay store, which must also be in `Btcpay:Stores`) and `Platform:Payments:StrikeAccount` (placeholder `strike-business`). These are the platform's own revenue, never a sale (P1). The invoices go through the normal payment pipeline with order reference `platform-{id}`. The first paid invoice credits the fee account once, at the locked USD amount. A second payment, a reversal or a rail review goes to review, and nothing is taken back automatically. `TitleListing` lists a title only once its fee is paid; adult titles go to the holding queue (D5).
- **Prepaid pool** (#111, P2). Top-ups of $1 to $10,000 go the same way as listing fees and are credited at the request's locked USD amount. The pool is closed-loop: a ledger check constraint allows only the known fee-account row types (in USD, with an idempotency key), so nothing can spend credit on refunds, buyers or transfers. Unused credit is paid back only after the account closes: an operator sends it to an address the developer gives, then records it with `FeeAccounts.RecordClosureRefundAsync`. Balance alerts link to `/developer/fees?topup={dollars}`, which fills in the form; paying takes one tap.
- **ACH debits** (#113, `FeeDebits`, `FeeDebitScheduler` in the Worker). A developer links a mandate through the ACH provider's tokenized linking; only the provider's token is stored, never account or routing numbers, plus a hash of the authorization text they accepted. The Worker announces a debit when owed fees reach `Fees:Debits:ThresholdMinor` ($500), or monthly from `MinimumMinor` ($10), and takes it `NoticeBankingDays` (2) banking days later, never for more than announced or still owed. Fees paid meanwhile reduce or cancel it. Returns: R01/R09 are re-presented up to twice and pause sales if not fixed within 7 days; R02/R03/R04 end the mandate; R10/R11/R29 end it and pause sales at once; any other code goes to review. Every step is a ledger row. Without a fee collector nothing is debited and nobody is paused (P8), and an empty pool never pauses a developer with a mandate (P7). Pauses (`SalesPauses`) stop new sales only, never libraries (P3).
- **Grace allowance and pool alerts** (#112, `FeeStanding`). A developer without an active ACH mandate sells against pool plus `Fees:Pool:GraceMinor` ($50): each checkout holds its fee under a per-developer lock, so simultaneous checkouts can't overdraw it, and a fee that doesn't fit is refused. Once settled fees use up the grace, new sales pause until a top-up or a mandate. Alerts go out at 50%, 20% and 0% of `Fees:Pool:TargetMinor` ($100), once per drop, with a one-tap top-up link. A developer with a mandate is never held, refused, paused or alerted over the pool (P7); nothing here reacts to a platform-side failure (P8). The worker reviews standing after every fee-account payment and hourly.
- **Build uploads** (#104, `BuildUploads`, `/developer/builds`). The page's script sends each installer in `Uploads:BlockSize` (16 MiB) blocks straight to a private quarantine container, with a grant that can only write that one blob and lasts 30 minutes; it asks for a new one as it runs low. Choosing the same file again resumes from the blocks already there. The server then checks every block arrived at its size and commits them. A version is never uploaded twice, and an upload left unfinished for 7 days is rejected. `Uploads:Adapter=Azure` uses user-delegation SAS with managed identity (`Uploads:Azure:ServiceUri`, placeholder `quarantine-storage`); on regtest, `Uploads:Azure:ConnectionString` points at Azurite, or `Uploads:Adapter=Fake` keeps blocks under `Uploads:FakeRoot` and takes them at `/uploads/fake/{token}`. Nothing mints a read grant for quarantine, so buyers can't reach it.
- **Upload checks** (#105, `UploadChecks` in the Worker). A committed upload is read once from quarantine to get its SHA-256 and its type from its bytes, never its name: Windows takes PE executables and MSI packages, macOS disk images and pkg installers, Linux AppImages, ELF binaries, deb, rpm and shell installers, and every OS takes zip, 7z, tar, gzip, xz, zstd and bzip2 archives. Limits: `Uploads:MaxFileBytes` (64 GiB) per file and `MaxVersionBytes` (192 GiB) per title version. A rejection says why and deletes the blob. `ViolationsForReview` (5) rejections within `ViolationWindow` (1 day) stop new uploads until an operator closes the review (`UploadReviews.CloseAsync`); abandoned uploads don't count.
- **Malware scan** (#106, `UploadPipeline` in the Worker, every 30 s). Nothing is checked until the upload's last write grant has expired, so the bytes can't change underneath. After the type check, `Uploads:Scanner=Defender` reads Defender for Storage's result from the blob's index tags (the developer's grant can't set tags). Clean passes the scan. Malicious, or a blob Defender already removed, rejects it, deletes it and opens a review of the developer's uploads. Error, Not scanned, any unknown value, or no result within `Uploads:ScanTimeout` (2 h) rejects it too: nothing is promoted unscanned. Files are capped at 50 GB, the most Defender scans. On regtest, `Uploads:Scanner=Fake` flags the EICAR test string.
- **Signed build manifests** (#107, ADR 0014, `BuildManifest`). Once an upload is hashed, the developer signs its manifest on `/developer/builds` with their Nostr key (a NIP-07 extension, or any signer, pasted back): a kind 8812 event whose content is a `sha256sum` line and whose tags name the host, title, OS, version, and the file's SHA-256, size and name. The signer must be the developer's bound key, and their NIP-05 pin must serve it right now. A manifest that doesn't fit is refused; one whose file isn't the uploaded bytes rejects the upload as a violation. A build is verified only with a clean scan and a signed manifest; none within `Uploads:ManifestTimeout` (7 days) rejects it.
- **Promotion** (#108, `UploadPromotion` in the Worker). A verified upload is copied once from quarantine to delivery storage at `sha256/{hex}` and hashed again on the way: R2 gets a multipart upload that completes only if the bytes still match, with `If-None-Match: *`, so nothing appears early and nothing is overwritten. An object already at that hash is reused. Then the quarantine copy is deleted and the build is created with its signed manifest; builds come only from promotion. Bytes that changed reject the upload and publish nothing. Every step is safe to retry. The worker uses its own R2 token (`Artifacts:R2:WriteAccessKeyId`, placeholder `r2-s3-write-credentials`); the web tier only presigns reads. On regtest the fake store writes read-only files under `Artifacts:FakeRoot`. Each build's `/builds/{id}/SHA256SUMS` and `/builds/{id}/manifest.json` are public and linked from the library.
- **Title management** (#68, `TitleManagement`, `/developer/titles`). A developer creates titles (the address under `/{dev-slug}/` never changes) and edits the store page (Markdown with no HTML, system requirements, content descriptors), the price (fixed or pay-what-you-want in dollars or sats, or free; dollars are parsed as decimal), the content rating, and a changelog for each version that has builds. Builds come only from promotion. Listing needs a price and the paid listing fee, and an adult title goes to the holding queue. Delisting stops new sales only. Price and status changes are written to the ledger. Every action checks that the title is the developer's, and a title that isn't theirs is a 404.
- **Age gate and adult titles** (#73, `CatalogVisibility`, `AgeGate`, `/age`). Browse and search use `CatalogVisibility.Visible`: listed titles of developers that aren't closed, never adult or held, and Mature only after the viewer confirms they are 18 or older (saved on the account, or in an encrypted cookie for guests; no ID collected, D15). Adult titles wait in the holding queue (D5). The worker logs the adult share daily and raises an error at 15%, 20% and 25%. See [docs/runbooks/adult-titles.md](docs/runbooks/adult-titles.md).
- **Storefronts** (#69, `Storefronts`, `/{dev-slug}`, `/developer/storefront`). Each developer's page shows their tagline, about page and the titles this viewer may see (`CatalogVisibility`). A paused developer's page stays up with purchase off; a closed developer's is a 404; reserved words never route here. Developer Markdown goes through `SafeMarkdown` (Markdig with raw HTML off; images become their alt text; only http, https and mailto links, with `rel="nofollow noopener noreferrer ugc"`). The accent colour comes from `/{dev-slug}/theme.css`, because the CSP allows no inline styles.
- **Product pages** (#70, `ProductPages`, `/{dev-slug}/{title-slug}`). The store page, system requirements, content descriptors, each version's platforms and changelog, and the price in both USD and sats (`PriceDisplay`). Conversion uses checkout's rate and checkout's rounding (dollars to sats up to a whole sat, sats to dollars down to a cent), so the page never promises less than the invoice asks; with no rate the page shows the developer's unit alone. Mature titles, and their checkout, send unconfirmed viewers to `/age`. Paused developers' titles show with purchase off; delisted titles are a 404 here and stay in owners' libraries. The refund floor (`RefundPolicy.FloorDays`, 30) is shown next to the buy link.
- **Main feed and browsing** (#71, `CatalogFeed`, `/`, `/browse`). New releases (by first listing) and recently updated titles (a build published after first listing, from `titles.latest_build_at`, which promotion sets) across all developers, 24 a page up to page 50, optionally one tag (`?tag=`). Developers set up to 10 browse tags on the store page. Visibility is `CatalogVisibility`. Ordering columns have partial indexes on listed titles and tags a GIN index (`tags @> ARRAY[...]`).
- **Search** (#72, `CatalogSearch`, `/search`). Postgres full text, no separate engine. `titles.search_vector` and `developers.search_vector` are stored generated columns with GIN indexes (title name weighted A; tags, summary and developer name B; description C; English stemming; `catalog_tags_text` is an immutable wrapper for the tags). The query goes to `websearch_to_tsquery` as a parameter, so quotes, `-` and `or` work and input can't change the SQL. Input is trimmed, control characters dropped, cut to 100 characters. Results follow `CatalogVisibility`. 30 searches per minute per IP (`search` rate-limit policy).
- **Refund requests** (#117, `RefundRequests`, `/library/refund/{id}`, `/developer/refunds`). A buyer can ask within 30 days of purchase (`RefundPolicy.FloorDays`), even after playing, or within the developer's longer window (`developers.refund_window_days`, 30 to 365, set on `/developer/storefront`). The amount is the sats paid on the order line; the developer pays any network fee. The buyer names the destination: an address on this network, a Lightning Address, or a BOLT11 invoice for no more than the refund that lasts at least 7 days. Freeside never sends it and never refunds to the paying address (invariant 11). Abuse controls: a fourth refund in 90 days, or a rate over 25% once the buyer has 4 or more purchases in that time, makes the request the developer's call (`Discretionary`). Guests are counted per claim code. One live request per purchase. The developer's queue shows the time left under the 7-day SLA. The destination is kept in `refund_requests` only, never in the ledger or logs.
- **Refund execution** (#118, `RefundExecution`). The developer approves on `/developer/refunds` (the entitlement is frozen in the same transaction), sends the refund from their own wallet, and records proof: for an address, the signed transaction in hex, which must pay the buyer's address at least the refund; for the buyer's invoice, the preimage, which must hash to its payment hash and completes the refund at once; for a Lightning Address, the paid invoice (for at least the refund) and its preimage. One proof can't serve two refunds. A sent refund completes when the buyer confirms it arrived, or 7 days after it was recorded if the buyer hasn't said it didn't (the worker's hourly `RefundSweepService`). A disputed refund waits for an operator. Completion revokes the entitlement, then credits the fee back to the fee account, then closes the case, all in one transaction, each a ledger row. Only discretionary requests can be declined, with a reason. Freeside never sends money (P1, P2).
- **Refund SLA and strikes** (#119, `RefundSla`). An owed refund (floor or developer window, not discretionary) must be sent within 7 days of the request. The worker's hourly pass emails the developer 2 days before the deadline, and at the deadline records one strike per late request (`refund.strike` ledger row, `refund_requests.struck_at`) and emails them. A late refund is still owed. Three strikes in 365 days open the `refund-strikes` sales pause (`SalesPauses`) and log an error for an operator review; an operator ends it. Owners keep their titles (P3). `/developer/refunds` shows the strike count.
- **Developer dashboard** (#74, `DeveloperDashboard`, `/developer`). Sales per title for 30, 90 or 365 days or all time, in USD and sats, net of completed refunds. Every figure is computed from the ledger (`order.state` into Paid or PaidLate, `refund.completed`), never from a stored counter. Order lookup by ID shows only the developer's own orders, with the buyer's US state and a guest flag but no email, ZIP or account ID. Also shows owed refunds and the next deadline, refund strikes, and the fee account balance with the next announced debit.
- **US-only geo-gate** (#97, `GeoRule`, `IGeoLocator`). Checkout needs a declared US state and ZIP, which source the tax. An IP that maps outside the US is refused with a hint about VPNs. An unknown location (no provider, Tor, an unplaced VPN) goes by the declaration, and a US IP in another state is accepted and logged. The order keeps only the country, state and source, never the address. The provider is still a placeholder (`geoip`); regtest uses `Geo:Adapter=Fake`.
- **Guest claim codes** (#98, `ClaimCodes`, `/library`). A guest's code (256 bits, stored only as a SHA-256) opens their purchases. The buyer picks how to keep it: hold the code, or add it to an account, after which any of the account's sign-ins opens the purchase and the code stops working on its own. No email is kept for guests. A code that may have leaked can be replaced with a new one, which revokes the old. Entitlements never move; insert-only `claim_code_states` rows decide which codes still open them, and each change is a `claim.code` ledger row. Claim, add and replace are rate-limited per IP.
- **Rate limits** (#99, `RateLimitSetup`). Per client IP: sign-in and claim codes (`Auth:RateLimit`), starting a checkout or a free claim (`RateLimits:Checkout`, 10 per 10 minutes), search. Per account, in the database so they hold across instances: checkouts (`Payments:CheckoutsPerAccountPerHour`, 20), free claims (`Payments:FreeClaimsPerDay`, 20), downloads (30 per entitlement per hour). Every rejection is counted on `freeside.rate_limit.rejected`, tagged with the limit. Put `[EnableRateLimiting]` on the page model, because Razor Pages ignores it on handler methods.
- **Dual-rail orders** (#96, `DualRailObserver`). An order offered on-chain and over Lightning is paid by whichever settles first. Both settlements lock the order's row, so only the first grants the entitlement, takes the fee and issues the receipt. The other request is then cancelled from the outbox, after the payment commits. A second payment that lands anyway flags the order overpaid, and the developer refunds the duplicate.
- **Signed receipts and library export** (#102, ADR 0015, `ReceiptSigning`). Each receipt's payload names the order, developer, titles, version scope, a hash of the buyer identifier and the time. It is fixed in the payment's transaction, then signed by the worker as a compact JWS (ES256) with a Key Vault P-256 key (`Receipts:Adapter`; `Fake` on regtest). A trigger lets a receipt be signed once and never changed. Keys are published at `/.well-known/freeside-receipt-keys.json`. `/library?handler=Export` downloads the whole library as JSON, with receipts, keys and build checksums, so ownership can be proven offline.
- **Build retention** (#103, `BuildRetention`). Builds are never overwritten or deleted, and every version stays in owners' libraries. A developer may withdraw a build only if it isn't the current one for its OS and nobody has downloaded it. A withdrawn build drops out of libraries and downloads, can be restored for 30 days, and each step is a `build.retention` ledger row. A download and a withdrawal of the same build take the same lock, so a downloaded build can never be withdrawn.
- **Fee statements** (#115, `FeeStatement`, `/developer/fees/statement`). Monthly statements are replayed from the ledger: opening balance, every fee-account row with its effect on the balance, and closing balance. They are checked to reconcile and can be downloaded as CSV. Debit notices go out 2 banking days ahead (#113). `/help/funding` explains ACH debits, bitcoin-backed credit lines such as Strike's, and prepaid top-ups, for information only and with no referral.
- **Sales by buyer state** (#116, `SalesTaxReport`). Gross sales and order counts per buyer US state per calendar year, from the ledger, with refunds shown alongside and a count of orders whose IP placed the buyer in another state. A worker checks each state against its configured threshold (`Tax:Thresholds`; Indiana $100k is set) and raises an alert at 50%, 75%, 90% and 100%, once per level per year, so counsel can be consulted before nexus. Collecting tax (D7) is not built.
- **Reconciliation** (#120, #139, `PaymentReconciler`). The worker re-fetches every open invoice every 5 minutes through the same path as a webhook, so a missed webhook is caught (LUD-21 invoices are polled by their own poller). After 01:00 UTC it compares the previous day's invoices with their rails, the ledger and the platform's own accounts, and records each difference once in `reconciliation_drift`: a state the row missed, a row that disagrees with the ledger, a sale paid into a platform account (P1, logged as Critical), a platform payment in someone else's account, or a rail it couldn't reach. Drift never changes a payment or grants anything; it waits for an operator.
- **Operator console** (#80, `OperatorReviews`, `/operator`). One review queue over everything waiting for a person: developer applications, orders in review, upload reviews, sales pauses only a person ends (refund strikes, unauthorized ACH returns), locked payout changes, reconciliation drift, platform payments in review (listed only), and a random sample (10% by default) of newly listed titles. Operators are the accounts in `Operators:AccountIds` (configuration, never the database) with a passkey; everyone else gets a 404. Each answer needs a fresh passkey step-up and a reason, and goes through the owning service to the ledger as `operator:<account>`.
- **Ongoing monitoring** (#81, `DeveloperStanding`, daily in the worker) puts a developer in the operator console when any of three thresholds is crossed:
  - more than 20% of their paid orders in 90 days drew a refund request, once they have 10 or more paid orders;
  - 2 or more DMCA notices in 90 days;
  - 2 refund strikes in a year, one before the refund SLA pauses sales at 3.

  It only asks for a look: the pauses stay with the refund SLA and the repeat-infringer rule, and stop new sales only (P3). Closing an item starts a clean slate for that threshold.
- **Metadata curation** (#78, `TitleCuration`). Listing needs a summary, description, system requirements, a published build, and content descriptors for a Mature or Adult title, plus the developer's attestation that they own the title or have the rights to sell it (a ledger row under the current agreement version). A name that normalizes to, or within one or two letters of, another developer's listed title goes to the operator console, which clears or rejects it. Being mature or adult is never a reason to refuse (P10). Image collision checks wait for title media (#205).
- **Policy pages** (#129, #130, `/policies/content-standards`, `/policies/ownership`). The public pages render the versioned text in `docs/policies` (embedded at build time), so the page is always what the repository says; changes take public notice plus an ADR. Every page links both in its footer. The ownership page covers permanent download rights, what never removes a title from a library, build retention, signed receipts and export, and at least 90 days' notice with downloads open if Freeside ever shuts down. Counsel reviews both before launch (#126).
- **DMCA** (#128, `DmcaNotices`, `/dmca`, `/developer/dmca`). A public notice form collects the 17 U.S.C. § 512(c)(3) elements. An operator checks each notice in the console before anything happens (a deficient one is rejected, with the reason emailed). An upheld notice takes the title off new sales; owners keep their files (P3, counsel to confirm). The developer gets the notice and can counter-notify; the complainant gets the counter-notice, and the title comes back 11 business days later unless the operator records a court action. Three notices that hold within a year pause the developer's sales for review. Every step is a ledger row. Registering the designated agent with the Copyright Office is Doug's step.
- **Developer application** (#75, `DeveloperApplications`, `/developer/apply`). An account becomes a developer by applying. It needs a confirmed email, at least one passkey (needed for P4 payout changes; a developer can't remove their last passkey), proof of control of an HTTPS site (a `freeside-verify=` line at `/.well-known/freeside-verify.txt`, fetched over a hardened client; the same site later serves the NIP-05 pin, and Freeside's own hosts are refused), and acceptance of the current agreement version (a draft until counsel signs off, `PLACEHOLDER(developer-agreement)`, #126). A clean application is approved at once and creates the developer and storefront. A disposable email, or a company email whose domain doesn't match the site, sends it to review; operators approve or reject (the queue pages are #80). Every step is a `developer.application` ledger row.
- **Payout setup** (#76, #84, #88, `PayoutSetup`, `/developer/payouts`). The developer registers their Nostr key (npub or hex; the page can fill it from a NIP-07 extension) as `name@site` on the site verified in their application, and only once that site's `/.well-known/nostr.json` serves it. The first key is approved at once; a different key later waits for review. They then enter their wallet's xpub or descriptor (required, P9), an optional Strike handle and an optional Lightning Address, which must pass a LUD-21 probe (an invoice request at its minimum amount, nothing stored), and choose which Lightning rail goes first (D14). The server drafts the payload (salt from the browser, `seq`/`prev` from the chain, `not_before` now for a first config, otherwise the P4 delay plus 30 minutes) and the unsigned kind 8811 event. The developer's extension signs it, or they paste a signed event from a NIP-46 signer or the CLI. `PayoutConfigs` then checks everything again on submit. The secret key never reaches the server. On-chain goes to the wallet only until Strike's directed invoices are known to offer on-chain (D8).
- **Payout change protection** (#86, `PasskeyStepUp`, `/payouts/cancel`). Registering or changing the Nostr key, submitting payout settings and cancelling a change each need a passkey step-up within the last 5 minutes (a protected, HttpOnly, SameSite=Strict cookie bound to the account, set only after an assertion from one of that account's own passkeys). A change after the first config emails the developer, from the worker, with when it takes effect and a cancel link. The link works without signing in or the Nostr key (which may be what was stolen); its GET only shows the change, so mail scanners cancel nothing. A cancelled config never becomes active (`payout.change-cancelled` ledger rows are excluded wherever the active or pending config is computed), and cancelling locks further changes (`payout.changes-locked`) until an operator unlocks them. Not built yet: a Nostr DM notice, and a ledger row when a change takes effect.
- **Placeholders:** until there are Strike and ACH accounts, `Payments:Strike:Adapter=Fake` and `Fees:Collector:Adapter=Fake` select in-memory fakes. The launch profiles set both. Fakes are refused on any network but regtest; leave the settings unset to turn the rail or fee collection off.

### Regtest stack

Needs Docker with Compose v2. [`tools/regtest/compose.yml`](tools/regtest/compose.yml) runs BTCPay Server on **regtest** with bitcoind, NBXplorer and BTCPay's Postgres, plus the app's own Postgres, Mailpit, and a SOCKS5 proxy that stands in for the Tor sidecar. Every credential in it is a throwaway that works only on this local stack.

```sh
make regtest-up        # start, mine 101 blocks, wait until BTCPay is synchronized
make regtest-migrate   # apply the app's migrations to the stack's app database
make regtest-test      # smoke test, webhook end to end, and the proxy path
make regtest-capture-fixtures   # re-record the BTCPay webhook fixtures (tests/Fixtures)
make regtest-down      # stop, and delete every volume
tools/regtest/bitcoin-cli.sh -generate 1    # mine a block; any bitcoin-cli command works
```

| Service | Address (127.0.0.1 only) | Credentials |
|---|---|---|
| BTCPay Server | http://127.0.0.1:49392 | `admin@freeside.test` / `regtest-throwaway`, created by the first smoke test run |
| bitcoind RPC | 127.0.0.1:43782 | `freeside` / `regtest-throwaway`; wallet `default` |
| App Postgres 18 | 127.0.0.1:55432 | database `freeside`. Admin `freeside`, migrator login `freeside_migrator_login`, app login `freeside_app_login`; all `regtest-throwaway` |
| Mailpit | SMTP 127.0.0.1:1025, UI http://127.0.0.1:8025 | Accepts any |
| SOCKS5 proxy (3proxy) | 127.0.0.1:1080 | None; connects only to BTCPay's port, which it reaches as `btcpay:49392` |

- **Smoke test** (`tests/Freeside.Regtest.Tests`, trait `Category=Regtest`):
  - It creates a store with a throwaway watch-only BIP84 xpub. BTCPay never holds a private key.
  - It checks that invoices get fresh `bcrt1` addresses derived from that xpub, and that a paid invoice settles after one confirmation and not before.
  - It fails, rather than skips, when the stack is down. The CI `regtest` job runs it.
- **App database roles** are created only when its volume is first created. A stack started before PR 5 has none: run `make regtest-down` once, then `make regtest-up`.
- **Versions:** images are pinned by tag and digest. BTCPay, NBXplorer, bitcoind and BTCPay's Postgres match what the operator's Start9 node runs ([ADR 0013](docs/adr/0013-btcpay-on-operator-start9-node.md)): the StartOS [BTCPay](https://github.com/Start9Labs/btcpayserver-startos) and [Bitcoin Core](https://github.com/Start9Labs/bitcoin-core-startos) packages. When the node's package is updated, re-pin those four in `compose.yml` by hand.
- **Cloud sessions:** in a claude.ai/code session, the SessionStart hook in [`.claude/settings.json`](.claude/settings.json) starts dockerd, and the environment setup script pre-pulls the images.

### Repo checks

The `repo-checks` CI job runs these. They need only bash (and shellcheck):

```sh
tools/ci/check-action-pins.sh     # every workflow `uses:` is pinned to a full commit SHA with a `# vX.Y.Z` comment
tools/ci/check-image-pins.sh      # every compose `image:` is pinned as name:tag@sha256:<digest>
tools/ci/check-placeholders.sh    # PLACEHOLDER(<id>) markers in code match docs/plans/placeholders.md
tools/ci/tests/run.sh             # fixture tests for the three scripts
shellcheck tools/ci/*.sh tools/ci/tests/*.sh tools/claude-cloud/*.sh tools/regtest/*.sh
```

CodeQL (C# and GitHub Actions) and dependency review run as their own workflows on every pull request.

### Dependabot PRs and lock files

[Dependabot](.github/dependabot.yml) proposes weekly updates for NuGet packages, GitHub Actions, the SDK in `global.json`, and the app Postgres and Mailpit images in the regtest stack. It waits 7 days after each release; security updates skip the wait. It leaves the BTCPay stack's images alone: they follow the Start9 node (above).

A NuGet update can leave `packages.lock.json` stale in projects that reference the updated project ([dependabot-core #13950](https://github.com/dependabot/dependabot-core/issues/13950)). CI's `--locked-mode` restore then fails with `NU1004`. To fix it, check out the Dependabot branch, then run:

```sh
dotnet restore --force-evaluate
```

Commit the changed lock files to the same branch.

## Working rules

- `main` is protected. Every change lands through a PR with green CI.
- Claude Code cloud sessions (claude.ai/code) push to their own branches and open PRs; they never push to `main`.
- A change to architecture, security posture, custody or funds flow, data retention, product behavior or cost needs an ADR first ([`docs/adr/`](docs/adr/)).
- No secrets in the repo, in the cloud environment's variables, or in plaintext CI variables. Local, CI and cloud sessions use **regtest only**; mainnet credentials exist only in production (`AGENTS.md` §2, invariants 4 and 8).

## Next: Phase 0

IaC (Azure + R2), CI/CD, regtest harness (BTCPay compose), auth (email + passkey), ledger schema, `IPaymentRail`. See `project.md` §10. The PR-by-PR plan is [`docs/plans/phase-0.md`](docs/plans/phase-0.md); what is still stubbed out, and what you must supply to replace it, is in [`docs/plans/placeholders.md`](docs/plans/placeholders.md).

## License

None yet. Without a `LICENSE` file, all rights are reserved.
