#!/usr/bin/env bash
# Dependency vulnerability scan (issue #193, ADR-0039): fails on high or critical.
# GitHub Actions runs it now; GitLab CI reuses it after the move (#112).
#   scripts/scan-dependencies.sh
# Needs the .NET SDK (src/EgxGenesis.slnx) and Node.js (web/package-lock.json).
set -euo pipefail
cd "$(dirname "$0")/.."

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

echo "scan-dependencies: restoring .NET packages"
dotnet restore src/EgxGenesis.slnx --nologo --verbosity quiet -warnaserror:NU1900,NU1905
dotnet list src/EgxGenesis.slnx package --vulnerable --include-transitive --no-restore --format json > "$work/dotnet.json"
node scripts/lib/vulnerabilities.mjs dotnet "$work/dotnet.json"

echo "scan-dependencies: auditing npm packages"
# npm writes JSON even when it exits 1 for a high or critical finding.
npm_status=0
npm audit --prefix web --json --package-lock-only --include=dev --include=optional --include=peer \
  --audit-level=high > "$work/npm.json" || npm_status=$?
node scripts/lib/vulnerabilities.mjs npm "$work/npm.json"
if [[ "$npm_status" -ne 0 ]]; then
  echo "scan-dependencies: npm audit failed with exit code $npm_status" >&2
  exit 2
fi
