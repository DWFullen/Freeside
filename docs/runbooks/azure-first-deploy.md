# Runbook: first deploy to Azure

Who: the operator. Everything here is outside the repository: accounts,
secrets and anything that costs money. Claude sessions never do these steps
(project instructions; ADR 0012). Do them in order. Each step names the issue
that tracks it.

## 1. GitHub settings (#41, #42)

- Ruleset on `main`: require a pull request, require the checks `build-test`,
  `regtest`, `repo-checks`, `analyze (csharp)`, `analyze (actions)`,
  `dependency-review` and `terraform-static`, and block force pushes and deletion.
- Security: Dependabot alerts and security updates, secret scanning with push
  protection, private vulnerability reporting, and "require actions to be
  pinned to a full-length commit SHA". Code scanning default setup stays off.

## 2. Entra operator group

Create a security group named `freeside-operators` and add yourself. Its
object ID goes in the GitHub variable `OPERATOR_ENTRA_GROUP_ID` (step 4). It
becomes the Postgres administrator.

## 3. Azure bootstrap (#43)

Follow [`infra/bootstrap/README.md`](../../infra/bootstrap/README.md): first
apply on local state, migrate the state into the account it created, delete
the local state file.

## 4. GitHub variables, secrets and Environments (#43)

From the bootstrap outputs, as `infra/bootstrap/README.md` step 4 lists:
`AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` (secrets),
`TFSTATE_RESOURCE_GROUP`, `TFSTATE_STORAGE_ACCOUNT`, `OPS_KEY_VAULT`, the nine
`AZURE_CLIENT_ID_<ENV>_<PLAN|APPLY|PUSH>` variables, and `OPERATOR_ENTRA_GROUP_ID`.

Create the Environments `dev`, `uat` and `prod`, each limited to `main`, with
required reviewers (yourself) on `uat` and `prod`.

## 5. Cloudflare (#44)

1. Set the account ID as the GitHub variable `CLOUDFLARE_ACCOUNT_ID`.
2. Per environment, create two account API tokens with **Workers R2 Storage**
   permission only: Read (plan) and Edit (apply). Store them in the ops Key
   Vault as `cloudflare-api-token-<env>-read` and `-write`.
3. In `infra/bootstrap`: `terraform apply -var=ops_secrets_ready=true`, so
   each CI identity can read its one token.
4. After the first apply has created the bucket (step 6), create two R2 API
   tokens per environment in the Cloudflare dashboard (R2 → Manage API
   tokens), each limited to the bucket `freeside-<env>-builds`:
   - Object Read only → app Key Vault `r2-access-key-id`, `r2-secret-access-key`;
   - Object Read & Write → `r2-write-access-key-id`, `r2-write-secret-access-key` (worker only).
   Set them as in step 8.

## 6. First environment apply

Merge any infra change, or re-run the Terraform workflow on `main`. dev
applies first. uat and prod wait for your approval in the Actions tab. Read
the "address -> action" summary before approving.

After the first apply of uat and prod, approve Front Door's Private Link
connection to the Container Apps environment (Azure creates it pending):

```sh
az network private-endpoint-connection list --id <container-apps-environment-id> --query "[?properties.privateLinkServiceConnectionState.status=='Pending'].id" -o tsv
az network private-endpoint-connection approve --id <connection-id> --description "Freeside Front Door"
```

## 7. DNS (placeholder `front-door-dns`)

At your DNS host, per environment, using the environment's Terraform outputs
(`front_door_endpoint`, `custom_domain_txt`):

| Record | Name | Value |
|---|---|---|
| TXT | `_dnsauth.<host>` | `custom_domain_txt` |
| CNAME (ALIAS/ANAME at the apex) | `<host>` | `front_door_endpoint` |

Hosts: `dev.freesidegames.com`, `uat.freesidegames.com`, `freesidegames.com`.
Front Door issues and renews the certificates once the TXT record validates.

## 8. App secret values

The app Key Vault's firewall is closed. To set values:

1. Set the GitHub variable `OPERATOR_IP_RANGES` to `["<your public IP>/32"]` and
   re-run the environment's apply.
2. Give yourself Key Vault Secrets Officer on the vault (Owner can grant it):
   `az role assignment create --assignee <your object id> --role "Key Vault Secrets Officer" --scope <vault id>`.
3. Set each value from your clipboard, never a file or chat:
   `az keyvault secret set --vault-name <vault> --name <name> --value "$(pbpaste)"`.
   Names are in `docs/plans/placeholders.md`: BTCPay (#45, following
   `docs/runbooks/btcpay-start9-setup.md`), email (#17), R2 (#44).
4. Add each name you set to `APP_SECRETS_READY_<ENV>` (a JSON list).
5. Clear `OPERATOR_IP_RANGES`, remove your Secrets Officer role, and re-run the apply.

## 9. Images and the migrate job (#40)

1. After the environment's first apply, set `ACR_LOGIN_SERVER_<ENV>` to its
   `registry_login_server` output. The Images workflow on `main` (or Run
   workflow in the Actions tab) then pushes web, worker and tor to that
   registry with provenance and SBOM attestations. Pushing deploys nothing.
2. Copy the `APP_IMAGES_<ENV>` JSON from the push job's summary into that
   GitHub variable (`{"web":"...@sha256:...","worker":"...","tor":"..."}`),
   then re-run the apply. The apps, the migrate job and the Front Door origin
   are created only once all three digests are set.
3. Start the migrate job and check it succeeded (it is idempotent):
   ```sh
   az containerapp job start -g rg-freeside-<env> -n <migrate_job_name output>
   az containerapp job execution list -g rg-freeside-<env> -n <migrate_job_name output> -o table
   ```
   Its log lists the Entra principals it created, the role memberships and the
   migrations applied. The web and worker replicas restart until the first run
   has finished.
4. To verify an image before deploying it:
   `gh attestation verify oci://<registry>/freeside-web@sha256:<digest> -R DWFullen/Freeside`.

Every later deploy is the same: new digests in `APP_IMAGES_<ENV>`, approve the
apply, start the migrate job. Migrations must stay compatible with the running
code for one release (add first, remove a release later), because the old
revision serves traffic until the new one is ready.

*Hypothesis to confirm on the first dev run:* the migrator, as a Postgres
Entra administrator, can create roles and grant on the `freeside` database's
`public` schema. If the job fails there, run `bootstrap-roles.sql` once as the
operator group (also an administrator) and start the job again.

## 10. Operator account

Sign in to the site with a passkey, copy your account ID from `/account`, and
put it in the GitHub repository variable `OPERATOR_ACCOUNT_IDS_DEV` (`_UAT`, `_PROD`
for the others: each environment has its own database, so its own IDs) as a JSON list
(placeholder `operator-accounts`, #80), and re-run the apply.

## 11. Email (placeholder `email-provider`, #17, ADR 0017)

Email works from the first apply: the worker sends through Azure Communication
Services with its managed identity, from the Azure-managed domain (the
`email_from` output, `DoNotReply@<guid>.azurecomm.net`). That domain allows
only 10 emails an hour, so dev stays on it and uat and prod move to their own
domain. There is no secret to set.

For uat (`mail.uat.freesidegames.com`) and prod (`freesidegames.com`):

1. After the environment's apply, read its `email_dns_records` output and add
   the four records at your DNS host: Domain (TXT), SPF (TXT), DKIM and DKIM2
   (CNAMEs). Use the names and values exactly as given.
2. Once, for all environments, add DMARC as a TXT record at
   `_dmarc.freesidegames.com`: `v=DMARC1; p=quarantine; adkim=s; aspf=s`.
   After two weeks of normal sending, change `p=quarantine` to `p=reject`.
3. Set the GitHub variable `EMAIL_DOMAIN_STATE_<ENV>` to `dns-set` and re-run
   the apply. Terraform asks Azure to verify each record.
4. Wait until all four entries in the `email_verification_states` output show
   `Verified` (re-run the plan to refresh it; usually minutes, up to a day
   while DNS propagates). If one failed because DNS hadn't propagated, press
   **Verify** next to it on the domain in the portal: that only re-checks DNS.
5. Set `EMAIL_DOMAIN_STATE_<ENV>` to `verified` and re-run the apply. The
   domain is linked, a `no-reply` sender named "Freeside" is created, and the
   worker sends from `Freeside <no-reply@<domain>>`.
6. Prod, before public launch: ask Azure Support for higher sending limits on
   the prod domain (the default is 30 a minute and 100 an hour, shared by
   every environment in the subscription). Microsoft requires a failure rate
   under 1%.

*To confirm on the first dev run:* that a sign-in link arrives. If the worker
logs a 403 from `communication.azure.com`, the custom role isn't enough; say
so in #17, and the fix is the built-in Communication and Email Service Owner
role (ADR 0017, Consequences).
