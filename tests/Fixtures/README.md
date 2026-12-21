# Test fixtures

## `btcpay-2.5.1/`

Real webhooks from BTCPay Server 2.5.1, the version on the operator's Start9 node ([ADR 0013](../../docs/adr/0013-btcpay-on-operator-start9-node.md)). The webhook contract tests replay them.

- **`<scenario>-<nn>-<event>.json`** is the exact request body. **`.sig`** is its `BTCPay-Sig` header.
- **The bodies are signed byte for byte**, so never edit or reformat them. `.gitattributes` and `.editorconfig` keep git and editors from changing their line endings.
- **Everything is regtest-only:** a throwaway store and xpub, and the throwaway webhook secret `regtest-fixture-webhook-secret-0001` (`BtcpayFixtureCapture.FixtureSecret`).

| Scenario | What happens |
|---|---|
| `paid` | Invoice created, part paid, the rest paid (with the network fee BTCPay adds after a first payment), one confirmation, settled. Then a redelivery of the settled event (`isRedelivery: true`, same `originalDeliveryId`) |
| `invalid` | Invoice created, then marked invalid by hand, which is what our cancel does |
| `expired` | Invoice created with a one-minute expiry, part paid, then expired (`InvoiceExpired`, then `InvoiceExpiredPaidPartial`) |

**Re-record them** after BTCPay is upgraded:

```sh
make regtest-up
make regtest-capture-fixtures   # about two minutes: one invoice has to expire
```
