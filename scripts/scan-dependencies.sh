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
dotnet restore src/EgxGenesis.slnx --nologo --verbosity quiet
dotnet list src/EgxGenesis.slnx package --vulnerable --include-transitive --no-restore --format json > "$work/dotnet.json"
node scripts/lib/vulnerabilities.mjs dotnet "$work/dotnet.json"

echo "scan-dependencies: auditing npm packages"
# npm exits non-zero when it finds anything; the JSON report is still written.
npm audit --prefix web --json > "$work/npm.json" || true
node scripts/lib/vulnerabilities.mjs npm "$work/npm.json"
