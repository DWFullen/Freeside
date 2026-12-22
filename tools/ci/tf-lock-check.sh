#!/usr/bin/env bash
# Every Terraform root commits .terraform.lock.hcl with h1 hashes for linux_amd64,
# darwin_arm64 and windows_amd64 (ADR 0012). Dependabot records linux_amd64 only
# (dependabot-core #5225); fix with:
#   terraform providers lock -platform=linux_amd64 -platform=darwin_arm64 -platform=windows_amd64
set -euo pipefail
roots=("$@")
[ ${#roots[@]} -eq 0 ] && mapfile -t roots < <(find infra -name 'versions.tf' -not -path '*/.terraform/*' -not -path '*/modules/*' -exec dirname {} \; | sort)
failures=0
for root in "${roots[@]}"; do
  lock="$root/.terraform.lock.hcl"
  if [ ! -f "$lock" ]; then
    echo "tf-lock-check: $root has no .terraform.lock.hcl" >&2
    failures=$((failures + 1))
    continue
  fi
  # Each provider block needs at least three h1: hashes, one per platform.
  if ! awk '
    /^provider / { if (name != "" && h1 < 3) { print name; bad = 1 } name = $2; h1 = 0 }
    /"h1:/ { h1++ }
    END { if (name != "" && h1 < 3) { print name; bad = 1 } exit bad }
  ' "$lock" >/tmp/tf-lock-short.$$; then
    echo "tf-lock-check: $lock lacks three-platform hashes for: $(tr '\n' ' ' </tmp/tf-lock-short.$$)" >&2
    failures=$((failures + 1))
  fi
  rm -f /tmp/tf-lock-short.$$
done
[ "$failures" -eq 0 ] || exit 1
echo "tf-lock-check: ${#roots[@]} root(s) have three-platform hashes"
