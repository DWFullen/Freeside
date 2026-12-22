#!/usr/bin/env bash
# The app database restore drill (#124; AGENTS.md §7.5). Run by
# .github/workflows/db-restore-drill.yml, signed in as the environment's apply
# identity. Never run it from a Claude Code session.
#
#  1. Restores the environment's Postgres server, point in time, to a temporary
#     server with the fixed drill name (the restore-check job expects it).
#  2. Gives it a private endpoint in the source's subnet and private DNS zone,
#     since the server has no public access.
#  3. Starts the restore-check job and waits for it: the worker compares the
#     live database with the copy at the restore point (counts and a ledger
#     hash only).
#  4. Deletes the endpoint and the server, whatever happened.
# Prints names and timings only: never resource IDs, which carry the
# subscription ID.
#
# Hypotheses to confirm on the first run (labelled in docs/runbooks/restore-drills.md):
# a restore copies the server's Entra administrators; the apply identity may
# create servers and endpoints in the resource group and join the endpoint subnet.
set -euo pipefail

env="${1:?usage: db-restore-drill.sh <dev|uat|prod>}"
case "$env" in dev|uat|prod) ;; *) echo "unknown environment: $env" >&2; exit 2 ;; esac

rg="rg-freeside-$env"
src=$(az postgres flexible-server list -g "$rg" --query "[?starts_with(name, 'psql-freeside-$env-') && !ends_with(name, '-drill')].name | [0]" -o tsv)
[ -n "$src" ] || { echo "FAIL: no Postgres server in $rg" >&2; exit 1; }
drill="$src-drill"
job="caj-freeside-$env-restore-check"
pe="pe-$drill"
restore_point=$(date -u -d '-15 minutes' +%Y-%m-%dT%H:%M:%SZ)

cleanup() {
  echo "Cleaning up"
  az network private-endpoint delete -g "$rg" -n "$pe" --only-show-errors > /dev/null 2>&1 || true
  az postgres flexible-server delete -g "$rg" -n "$drill" --yes --only-show-errors > /dev/null 2>&1 || true
}
trap cleanup EXIT

if az postgres flexible-server show -g "$rg" -n "$drill" --only-show-errors > /dev/null 2>&1; then
  echo "FAIL: $drill already exists. A previous drill didn't clean up; delete it first." >&2
  trap - EXIT
  exit 1
fi

src_id=$(az postgres flexible-server show -g "$rg" -n "$src" --query id -o tsv)
src_pe=$(az network private-endpoint list -g "$rg" --query "[?privateLinkServiceConnections[0].privateLinkServiceId=='$src_id'].name | [0]" -o tsv)
[ -n "$src_pe" ] || { echo "FAIL: no private endpoint for $src" >&2; exit 1; }
subnet=$(az network private-endpoint show -g "$rg" -n "$src_pe" --query subnet.id -o tsv)
zone=$(az network private-endpoint dns-zone-group list -g "$rg" --endpoint-name "$src_pe" --query "[0].privateDnsZoneConfigs[0].privateDnsZoneId" -o tsv)

echo "Restoring $src to $drill as of $restore_point"
started=$(date -u +%s)
az postgres flexible-server restore -g "$rg" -n "$drill" --source-server "$src" --restore-time "$restore_point" \
  --only-show-errors -o none
restored=$(date -u +%s)
echo "Restore took $(( (restored - started) / 60 )) min"

drill_id=$(az postgres flexible-server show -g "$rg" -n "$drill" --query id -o tsv)
az network private-endpoint create -g "$rg" -n "$pe" --subnet "$subnet" --private-connection-resource-id "$drill_id" \
  --group-id postgresqlServer --connection-name "$pe" --only-show-errors -o none
az network private-endpoint dns-zone-group create -g "$rg" --endpoint-name "$pe" -n default \
  --private-dns-zone "$zone" --zone-name postgres --only-show-errors -o none

echo "Starting $job"
execution=$(az containerapp job start -g "$rg" -n "$job" --query name -o tsv)
status=Running
for _ in $(seq 1 60); do
  status=$(az containerapp job execution show -g "$rg" -n "$job" --job-execution-name "$execution" --query properties.status -o tsv)
  case "$status" in Succeeded|Failed|Stopped|Degraded) break ;; esac
  sleep 20
done
finished=$(date -u +%s)
echo "Check $status after $(( (finished - restored) / 60 )) min; drill total $(( (finished - started) / 60 )) min"
echo "The check's output (counts and the ledger hash) is in Log Analytics: ContainerAppConsoleLogs for $job, execution $execution."

if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
  {
    echo "### Database restore drill: $env"
    echo "| Restore point | Restore | Check | Total | Result |"
    echo "|---|---|---|---|---|"
    echo "| $restore_point | $(( (restored - started) / 60 )) min | $(( (finished - restored) / 60 )) min | $(( (finished - started) / 60 )) min | $status |"
    echo
    echo "Copy this row into docs/runbooks/restore-drills.md."
  } >> "$GITHUB_STEP_SUMMARY"
fi

[ "$status" = Succeeded ]
