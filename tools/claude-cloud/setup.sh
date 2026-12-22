#!/bin/bash
# Setup script for the Freeside cloud environment at claude.ai/code.
#
# This file is the reviewed copy. The live copy is pasted into:
#   claude.ai/code -> environment selector -> settings icon -> Setup script
# Change both together.
#
# Environment settings that go with this script
# ---------------------------------------------
# Network access: Custom, with "Also include default list of common package
#   managers" checked, plus these hosts:
#     builds.dotnet.microsoft.com   dotnet-install.sh default feed #1
#     ci.dot.net                    dotnet-install.sh default feed #2
#     aka.ms                        version resolution for --channel
#   The Trusted list has dotnet.microsoft.com and dot.net without a wildcard,
#   so none of these are covered by default. Feed hosts are from
#   dotnet/install-scripts src/dotnet-install.sh, get_feeds_to_use().
# Environment variables (readable by anyone using the environment: no secrets):
#     DOTNET_ROOT=/usr/share/dotnet
#     DOTNET_CLI_TELEMETRY_OPTOUT=1
#     DOTNET_NOLOGO=1
# API credentials: none. Never mainnet credentials, xpubs/descriptors or Strike
#   production keys in this environment (AGENTS.md §2, invariants 4 and 8).
#   A Strike sandbox key, if one exists (D8), goes under API credentials, not
#   environment variables.
#
# Constraints (claude.ai/code docs, "Configure cloud environments")
# ------------------------------------------------------------------
# - Must exit 0, or the session will not start.
# - Must finish in about 5 minutes, or the environment is not cached.
# - The cache is a filesystem snapshot: installed files and pulled images
#   persist; running processes (Postgres, docker compose) do not.
# - GitHub Release downloads from repos not attached to the session get 403
#   from the GitHub proxy. Install tools from vendor hosts or apt repos.
#
# What it installs
# ----------------
# - The .NET SDK version pinned in the repo's global.json (Dependabot bumps the
#   pin; this script follows it). Falls back to the latest 10.0 SDK if the repo
#   isn't cloned yet when the script runs.
# - shellcheck, for the repo checks (tools/ci). Best effort: CI runs it anyway.
# - The regtest stack's images (tools/regtest/compose.yml), pulled into the
#   cached snapshot so `make regtest-up` doesn't download them. Best effort.
#   dockerd isn't running while this script runs, so the script starts it for
#   the pull and stops it again. In each session, the SessionStart hook in
#   .claude/settings.json (tools/claude-cloud/session-start.sh) starts it.
#   Both steps need the repo on disk; without it they are skipped.
# - Terraform, at the exact version ADR 0012 pins, from releases.hashicorp.com
#   (in the default allow list), checked against a pinned SHA-256. Change the
#   version and hash together. Best effort: the Terraform CI workflow runs the same checks. Sessions
#   validate and lint only; nothing is planned or applied from a session.

set -euo pipefail

DOTNET_ROOT=/usr/share/dotnet
DOTNET_CHANNEL=10.0

# The repo, if it is already on disk.
repo_dir=""
for dir in "${CLAUDE_PROJECT_DIR:-}" "$PWD" /home/user/Freeside; do
  if [ -n "$dir" ] && [ -f "$dir/global.json" ]; then
    repo_dir="$dir"
    break
  fi
done

# The SDK version pinned in global.json ("sdk": { "version": ... }).
sdk_version=""
if [ -n "$repo_dir" ]; then
  sdk_version="$(sed -nE 's/^[[:space:]]*"version"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' "$repo_dir/global.json" | head -n 1)"
fi

installed_sdks="$("$DOTNET_ROOT/dotnet" --list-sdks 2>/dev/null || true)"
install_args=()
if [ -n "$sdk_version" ]; then
  grep -qF "$sdk_version [" <<<"$installed_sdks" || install_args=(--version "$sdk_version")
else
  grep -q "^${DOTNET_CHANNEL%%.*}\." <<<"$installed_sdks" || install_args=(--channel "$DOTNET_CHANNEL")
fi

if [ "${#install_args[@]}" -gt 0 ]; then
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh "${install_args[@]}" --install-dir "$DOTNET_ROOT"
fi

ln -sf "$DOTNET_ROOT/dotnet" /usr/local/bin/dotnet
dotnet --list-sdks

if ! command -v shellcheck >/dev/null 2>&1; then
  { apt-get update -qq && apt-get install -y -qq shellcheck; } \
    || echo "warning: shellcheck not installed; the repo-checks CI job still runs it"
fi

TERRAFORM_VERSION=1.16.4
# sha256 of terraform_1.16.4_linux_amd64.zip, from HashiCorp's SHA256SUMS.
TERRAFORM_SHA256=dc94af0eef1147718ad7c8daea792ed199e3e0492eec180d0adafa2a65a879df
if ! terraform version 2>/dev/null | grep -qx "Terraform v$TERRAFORM_VERSION"; then
  {
    curl -fsSL -o /tmp/terraform.zip "https://releases.hashicorp.com/terraform/$TERRAFORM_VERSION/terraform_${TERRAFORM_VERSION}_linux_amd64.zip" \
      && echo "$TERRAFORM_SHA256  /tmp/terraform.zip" | sha256sum -c --quiet \
      && unzip -oq /tmp/terraform.zip terraform -d /usr/local/bin \
      && rm -f /tmp/terraform.zip
  } || echo "warning: Terraform $TERRAFORM_VERSION not installed; the Terraform CI workflow still checks infra/"
fi

compose_file="$repo_dir/tools/regtest/compose.yml"
if [ -n "$repo_dir" ] && [ -f "$compose_file" ] && command -v dockerd >/dev/null 2>&1; then
  dockerd_pid=""
  if ! docker info >/dev/null 2>&1; then
    dockerd >/tmp/dockerd-setup.log 2>&1 </dev/null &
    dockerd_pid=$!
    for _ in $(seq 1 30); do
      docker info >/dev/null 2>&1 && break
      sleep 1
    done
  fi
  docker compose -f "$compose_file" pull --quiet \
    || echo "warning: regtest images not pre-pulled; make regtest-up will pull them"
  if [ -n "$dockerd_pid" ]; then
    kill "$dockerd_pid" 2>/dev/null || true
    wait "$dockerd_pid" 2>/dev/null || true
  fi
else
  echo "warning: regtest images not pre-pulled (no repo checkout or no dockerd)"
fi
