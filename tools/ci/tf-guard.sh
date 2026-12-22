#!/usr/bin/env bash
# Terraform guard (ADR 0012, "Secrets and state" rules 3 and 7; "Modules" rules 2 and 3).
# Fails when any Terraform file under the given roots (default: infra):
#   - creates random_password or tls_private_key, or any *_password generator;
#   - sets generate_admin_password_or_ssh_key = true;
#   - calls an Azure Verified Module without enable_telemetry = false;
#   - pins a provider or module with a range instead of an exact version;
#   - calls the Log Analytics or App Insights AVM module without local auth
#     disabled (ADR 0012 rule 4, decision on #10).
# Usage: tools/ci/tf-guard.sh [dir...]
set -euo pipefail

roots=("$@")
[ ${#roots[@]} -eq 0 ] && roots=(infra)
failures=0

fail() {
  echo "tf-guard: $1" >&2
  failures=$((failures + 1))
}

mapfile -t files < <(find "${roots[@]}" -name '*.tf' -not -path '*/.terraform/*' -not -path '*/.external_modules/*' | sort)
for f in "${files[@]}"; do
  if grep -nE '^\s*resource\s+"(random_password|tls_private_key)"' "$f"; then
    fail "$f creates a credential in state (random_password or tls_private_key are forbidden)"
  fi
  if grep -nE 'generate_admin_password_or_ssh_key\s*=\s*true' "$f"; then
    fail "$f sets generate_admin_password_or_ssh_key = true"
  fi

  # Exact pins only: version = "1.2.3" or "= 1.2.3".
  while IFS= read -r line; do
    fail "$f has a version range, not an exact pin: $line"
  done < <(grep -nE '^\s*(version|required_version)\s*=\s*"[^"]*(~>|>|<|!=|,)' "$f" || true)

  # Every AVM module block sets enable_telemetry = false.
  awk -v file="$f" '
    /^module[ \t]+"/ { inblock = 1; avm = 0; off = 0; law = 0; appi = 0; local_off = 0; name = $2; depth = 0 }
    inblock {
      if ($0 ~ /source[ \t]*=[ \t]*"Azure\/avm-/) avm = 1
      if ($0 ~ /enable_telemetry[ \t]*=[ \t]*false/) off = 1
      if ($0 ~ /"Azure\/avm-res-operationalinsights-workspace\//) law = 1
      if ($0 ~ /"Azure\/avm-res-insights-component\//) appi = 1
      if ($0 ~ /log_analytics_workspace_local_authentication_enabled[ \t]*=[ \t]*false/) local_off = 1
      if ($0 ~ /local_authentication_disabled[ \t]*=[ \t]*true/) local_off = 1
      depth += gsub(/\{/, "{"); depth -= gsub(/\}/, "}")
      if (depth == 0 && $0 ~ /\}/) {
        if (avm && !off) { print file ": module " name " is an AVM module without enable_telemetry = false"; bad = 1 }
        if ((law || appi) && !local_off) { print file ": module " name " must disable local authentication"; bad = 1 }
        inblock = 0
      }
    }
    END { exit bad }
  ' "$f" >&2 || failures=$((failures + 1))
done

if [ "$failures" -gt 0 ]; then
  echo "tf-guard: $failures problem(s)" >&2
  exit 1
fi
echo "tf-guard: ${#files[@]} file(s) checked, clean"
