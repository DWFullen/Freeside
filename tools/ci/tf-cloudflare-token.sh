#!/usr/bin/env bash
# Reads this environment's Cloudflare API token from the ops Key Vault and
# hands it to later steps as CLOUDFLARE_API_TOKEN, masked (ADR 0012, "Secrets
# and state" rule 1). Skipped for roots without the Cloudflare provider.
# Needs: ROOT, ENVIRONMENT, CLOUDFLARE_TOKEN_KIND (read|write), OPS_KEY_VAULT.
set -euo pipefail
if ! grep -q 'cloudflare/cloudflare' "$ROOT/versions.tf"; then
  echo "No Cloudflare provider in $ROOT; nothing to read."
  exit 0
fi
name="cloudflare-api-token-${ENVIRONMENT}-${CLOUDFLARE_TOKEN_KIND}"
token="$(az keyvault secret show --vault-name "$OPS_KEY_VAULT" --name "$name" --query value -o tsv)"
if [ -z "$token" ]; then
  echo "::error::$name is empty in the ops Key Vault" >&2
  exit 1
fi
echo "::add-mask::$token"
echo "CLOUDFLARE_API_TOKEN=$token" >> "$GITHUB_ENV"
echo "Read $name."
