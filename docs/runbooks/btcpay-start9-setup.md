# Runbook: BTCPay Server on the Start9 node

| Field | Value |
|---|---|
| Applies to | Prod (mainnet, the operator's Start9 node) and dev/uat (signet, `btcpay-signet-host`) |
| Decisions | [ADR 0013](../adr/0013-btcpay-on-operator-start9-node.md) (BTCPay on Start9, D20), #132 (Tor onion service, D21) |
| Who | The operator (Doug). Nothing here runs from a Claude session |
| Check | `check-btcpay` on the worker (step 9) must pass before the BTCPay rail is enabled in an environment |

The app reaches BTCPay only through the Tor client sidecar in each Container App (`socks5://127.0.0.1:9050`). BTCPay reaches the app through the public URL (`https://<env host>/webhooks/btcpay/{storeId}`). Nothing on the node is opened to the internet.

Placeholders filled by this runbook (see `docs/plans/placeholders.md`): `btcpay-base-url`, `btcpay-api-key`, `btcpay-provisioning-key`, `btcpay-webhook-secret-platform`, `btcpay-mainnet-xpub`, `btcpay-signet-host`.

## 1. Packages

1. In the StartOS Marketplace, install **Bitcoin Core** and let it sync fully. Pruning is fine for BTCPay (NBXplorer tracks only its own wallets). Keep it unpruned if the node also serves your own wallet.
2. Install **BTCPay Server**. It depends on Bitcoin Core and installs NBXplorer with it. Leave Lightning off: the platform receives Lightning through Strike (D6), and developer stores never use an internal node (`project.md` §4.2).
3. Install **Tor**, then add an **onion service (HTTP)** to BTCPay's `main` interface. Copy the `.onion` address. That is the BTCPay base URL, `http://<56 chars>.onion` (Tor already encrypts and authenticates the onion end to end).
4. Write down the installed BTCPay version. If it differs from the pin in `tools/regtest/compose.yml`, re-pin first (step 11).

## 2. Lock down the admin

1. Create the admin account at the onion URL (or the LAN address) from the node's own network.
2. **Server settings → Policies:** turn **off** "Allow anyone to create an account" (registrations off).
3. **Account → Two-factor / Passkeys:** add a passkey, or TOTP plus a hardware key. Save the recovery codes offline.
4. **Server settings → Policies:** keep "Allow non-admins to use the internal Lightning node" and "Allow non-admins to create hot wallets" **off** (the defaults).
5. Do not install plugins unless an ADR asks for one.

## 3. API keys (minimal permissions, `AGENTS.md` §4.6)

Create two keys under **Account → API Keys**. Never paste either into a chat or a ticket.

| Key | Placeholder / secret name | Permissions | Used by |
|---|---|---|---|
| Rail key | `btcpay-api-key` | `btcpay.store.canviewinvoices`, `btcpay.store.cancreateinvoice`, `btcpay.store.canmanageinvoicestatus` (cancels the unpaid half of a dual-rail order), `btcpay.store.canviewstoresettings` | web and worker |
| Provisioning key | `btcpay-provisioning-key` | `btcpay.store.canmodifystoresettings` only (it covers stores, wallets and webhooks). It can change any store's xpub, which is why only the worker holds it | worker only; the web host refuses to start with it (P4) |

## 4. Platform store (fallback revenue store, `project.md` §4.6)

1. **Create store** "Freeside platform (prod)" (or "(uat)", "(dev)" on signet). Default currency USD.
2. **Wallet → Set up → Connect an existing wallet → Enter extended public key.** Paste the watch-only xpub or descriptor exported from the offline signing device (`btcpay-mainnet-xpub`; never a seed or xprv, invariant 1). Prefer BIP84 (`zpub`/`wpkh`) or BIP86 (`tr`).
3. Compare the first five addresses BTCPay shows against the signing device's own screen. Stop if any differs.
4. **Store settings → Checkout:** speed policy `MediumSpeed` (one confirmation, `AGENTS.md` §4.5). Invoice expiry 15 minutes, monitoring window 24 hours.
5. Note the **store ID** (Store settings → General). It is not a secret: put it in the GitHub variable `BTCPAY_PLATFORM_STORE_ID_<ENV>`.

## 5. Webhook

1. **Store settings → Webhooks → Create:** URL `https://<env host>/webhooks/btcpay/<store ID>` (for prod, `https://freesidegames.com/webhooks/btcpay/<store ID>`).
2. Events: `InvoiceReceivedPayment`, `InvoiceProcessing`, `InvoiceSettled`, `InvoiceExpired`, `InvoiceInvalid`, `InvoicePaymentSettled`. Automatic redelivery on.
3. BTCPay shows the secret once. It goes into Key Vault as `btcpay-webhook-secret-platform` (step 8).
4. Optional: a StartOS **outbound gateway** (for example a VPN) for the BTCPay package, so webhook calls don't leave from the home IP.

Developer stores are created by the worker through the provisioning key, each with its own webhook and secret. Don't create them by hand.

## 6. Backups and restore drill

1. **StartOS → System → Backups:** schedule an encrypted backup of BTCPay Server (its Postgres, with stores and invoices; whether NBXplorer's state is included isn't documented, so the drill always rescans) to a drive or network share that is **not** the node. Weekly at least, and after any store change.
2. Keep the signing device's seed backup separate from the node backup. The node backup holds xpubs only, but they are confidential (invariant 8): encrypt it and store it like a secret.
3. **Restore drill, every 6 months and after each StartOS major update:**
   1. Restore the latest backup on a spare machine or a fresh StartOS install, with the network unplugged from production.
   2. Let Bitcoin Core sync, then in BTCPay run **Wallet → Settings → Rescan** for the platform store so NBXplorer rebuilds the UTXO set. Raise the gap limit above the longest run of expired invoices first (`AGENTS.md` §4.9), or payments look missing.
   3. Compare the restored store's invoice list and balance with production. Record the result and the time it took in the drill log (#124).
   4. Wipe the spare.

## 7. Power and alerts

1. Put the node on a UPS that can last at least 15 minutes and signals a clean shutdown.
2. On the app side an outage opens the BTCPay rail's breaker and checkout fails over to the other rails (`project.md` §4.2); the breaker metric and its alert come with #121. In StartOS, turn on notifications for low disk space and for a package stopping.

## 8. Secrets into Key Vault (per environment)

Follow `docs/runbooks/azure-first-deploy.md` step 7 (open the vault firewall to your IP, set, close it again). Secret names:

| Secret | Value |
|---|---|
| `btcpay-base-url` | The onion URL from step 1.3 |
| `btcpay-api-key` | The rail key |
| `btcpay-provisioning-key` | The provisioning key |
| `btcpay-webhook-secret-platform` | The webhook secret from step 5.3 |

Then add the four names to `APP_SECRETS_READY_<ENV>` and set `BTCPAY_PLATFORM_STORE_ID_<ENV>`. The next `terraform apply` (approved by you in the GitHub environment) wires them in. While any is missing, the BTCPay rail's breaker stays open; it never falls back to a fake.

## 9. Connection check

From your own machine, signed in with `az login` as a member of the operator group:

```sh
az containerapp exec -g rg-freeside-<env> -n <worker app name> --container worker \
  --command "dotnet Freeside.Worker.dll check-btcpay"
```

Every line must read `ok` (or `skip` with a reason):

- the five health round trips, with times in milliseconds (if the median is above about 3 s and checkout feels slow, ADR 0013 says to move to StartTunnel);
- `synchronized`;
- the server version matching the regtest pin;
- for each store: the speed policy, and the newest invoice address carrying the environment's prefix (`bc1` on mainnet, `tb1` on signet; invariant 4);
- for each store: the newest webhook delivery redelivered and acknowledged by the app (BTCPay needs at least one past delivery; create and expire one test invoice first if the store is new).

The check never prints the onion URL or any key. It changes nothing except asking BTCPay to redeliver one webhook, which the app treats as a duplicate.

## 10. Signet host for dev and uat (`btcpay-signet-host`)

On a machine you control (a spare PC or a small VPS you own; not the mainnet node):

1. Install [`btcpayserver-docker`](https://github.com/btcpayserver/btcpayserver-docker) with `NBITCOIN_NETWORK=signet`, `BTCPAYGEN_CRYPTO1=btc` and no Lightning. Its default setup publishes BTCPay as a Tor onion service; the address is on the server's **Server settings → Services** page. Pin `BTCPAY_IMAGE` to the same version as the regtest compose.
2. Repeat steps 2 to 9 with **separate** stores for dev and uat, a separate signet xpub per store, and separate keys and webhook secrets (`AGENTS.md` §4.2). Nothing is shared with prod.

## 11. After a Start9 package update

1. Read the BTCPay release notes for Greenfield API or webhook changes.
2. Update the `btcpayserver/btcpayserver` image (version and digest) in `tools/regtest/compose.yml`, and `BtcpayConnectionCheck.ExpectedServerVersion`. A test keeps the two equal.
3. Re-record the webhook fixtures if the payloads changed (`tests/Freeside.Web.Tests/Fixtures/btcpay-<version>`), open a PR, and let CI run the regtest suite.
4. Run `check-btcpay` in each environment.
