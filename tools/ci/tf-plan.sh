#!/usr/bin/env bash
# Plan (and optionally apply) one environment root in CI (ADR 0012).
#   tf-plan.sh plan    read-only identity: plan with -lock=false, publish the
#                      changes and the plan hash (GITHUB_OUTPUT "hash").
#   tf-plan.sh apply   write identity: plan again, stop unless the hash equals
#                      EXPECTED_HASH, then apply that plan file.
# Logs and the job summary show only "address -> action". Terraform's own
# stdout (full plan and apply output) goes to a file inside the runner that is
# never uploaded. The plan file is never uploaded.
# Needs: ROOT, ENVIRONMENT, TFSTATE_STORAGE_ACCOUNT, TFSTATE_RESOURCE_GROUP,
# ARM_* (OIDC), and EXPECTED_HASH for apply.
set -euo pipefail
mode="${1:?plan or apply}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

: "${TFSTATE_STORAGE_ACCOUNT:?set the TFSTATE_STORAGE_ACCOUNT variable}"
: "${TFSTATE_RESOURCE_GROUP:?set the TFSTATE_RESOURCE_GROUP variable}"

terraform -chdir="$ROOT" init -lockfile=readonly \
  -backend-config="resource_group_name=$TFSTATE_RESOURCE_GROUP" \
  -backend-config="storage_account_name=$TFSTATE_STORAGE_ACCOUNT" \
  -backend-config="container_name=$ENVIRONMENT" \
  -backend-config="key=$ENVIRONMENT.tfstate" \
  -backend-config="use_azuread_auth=true" \
  -backend-config="use_oidc=true" >"$work/init.log"

lock=true
[ "$mode" = plan ] && lock=false
terraform -chdir="$ROOT" plan -lock="$lock" -no-color -out="$work/tfplan" >"$work/plan.log"

terraform -chdir="$ROOT" show -json "$work/tfplan" >"$work/plan.json"
hash="$(jq -S '{resource_changes, output_changes}' "$work/plan.json" | sha256sum | cut -d' ' -f1)"
changes="$(jq -r '.resource_changes[]? | select(.change.actions != ["no-op"]) | "\(.address) -> \(.change.actions | join(","))"' "$work/plan.json")"

{
  echo "### Terraform $mode: $ENVIRONMENT"
  echo
  if [ -z "$changes" ]; then
    echo "No changes."
  else
    echo '```'
    echo "$changes"
    echo '```'
  fi
  echo
  echo "Plan hash: \`$hash\`"
} >>"${GITHUB_STEP_SUMMARY:-/dev/stdout}"
echo "${changes:-No changes.}"

if [ "$mode" = plan ]; then
  echo "hash=$hash" >>"${GITHUB_OUTPUT:-/dev/null}"
  exit 0
fi

: "${EXPECTED_HASH:?no plan hash from the plan job}"
if [ "$hash" != "$EXPECTED_HASH" ]; then
  echo "::error::The plan changed between the plan job and this job ($EXPECTED_HASH -> $hash). Nothing was applied." >&2
  exit 1
fi
if [ -z "$changes" ]; then
  echo "Nothing to apply."
  exit 0
fi
terraform -chdir="$ROOT" apply -no-color -auto-approve "$work/tfplan" >"$work/apply.log"
echo "Applied $ENVIRONMENT."
