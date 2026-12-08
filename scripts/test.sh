#!/usr/bin/env bash
# Run all tests. Called by CI and developers alike (ADR-0039).
set -euo pipefail
cd "$(dirname "$0")/.."

# The Phase 0 spikes run against PostgreSQL; P2 also needs Keycloak (ADR-0014)
# and P10 needs ClamAV (ADR-0028). The first ClamAV start downloads signatures.
docker compose up -d --wait postgres keycloak clamav

npm exec --prefix web --no -- playwright install --only-shell chromium

node --test web/tests/offline-browser-check.mjs
dotnet test src/EgxGenesis.slnx
npm test --prefix web
