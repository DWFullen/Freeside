# Runbooks

| Runbook | When |
|---|---|
| [operator-setup-checklist.md](operator-setup-checklist.md) | From main to the first test of the website |
| [azure-first-deploy.md](azure-first-deploy.md) | The first deploy to Azure, and setting secret values |
| [btcpay-start9-setup.md](btcpay-start9-setup.md) | Setting up BTCPay on the Start9 node, backups and the restore drill |
| [stuck-invoice.md](stuck-invoice.md) | An invoice that won't settle, or an order in review |
| [missed-webhooks.md](missed-webhooks.md) | Webhook rejections, inbox lag, Dead inbox rows, replay |
| [btcpay-restore.md](btcpay-restore.md) | The node or BTCPay's data is lost |
| [restore-drills.md](restore-drills.md) | The app database and BTCPay restore drills, and their log |
| [wallet-restore.md](wallet-restore.md) | Restoring a wallet, and the gap limit |
| [secret-compromise.md](secret-compromise.md) | A key or secret may be exposed: rotation for each one |
| [artifact-rollback.md](artifact-rollback.md) | A bad or malicious build was published |
| [strike-freeze.md](strike-freeze.md) | The platform's Strike account is frozen |
| [ach-provider-loss.md](ach-provider-loss.md) | The ACH provider is gone or down |
| [adult-titles.md](adult-titles.md) | The adult holding queue, adult share, and opening adult titles |

**The rail kill switch** used by several of these is the GitHub variable `DISABLED_RAILS_<ENV>`, a JSON list such as `["strike"]`. The next Terraform apply for that environment sets `Payments:Rails:<id>:Disabled` on the web and worker (infrastructure changes go through IaC only, invariant 14). Clear it and apply again to turn the rail back on.

Each runbook ends with how it has been exercised so far. #123 stays open until each has been run once on regtest or UAT.
