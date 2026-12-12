#!/usr/bin/env bash
# Run the tests. Called by CI and developers alike (ADR-0039).
#   scripts/test.sh        fast suite: everything except the Phase 0 spikes
#   scripts/test.sh --all  adds the Phase 0 spikes (CI runs this on main)
set -euo pipefail
cd "$(dirname "$0")/.."

if [[ "${1:-}" == "--all" ]]; then
  # The spikes need Keycloak (P2, ADR-0014), ClamAV (P10, ADR-0028) and a browser (P2, P4, P9).
  docker compose up -d --wait --no-recreate postgres keycloak clamav
  npm exec --prefix web --no -- playwright install --only-shell chromium
  npm run build --prefix web
  node --test web/tests/offline-browser-check.mjs web/tests/formio-bundles.mjs
  dotnet test src/EgxGenesis.slnx
else
  # The fast suite includes Keycloak login tests and the real Elsa Studio Chromium proof (#65).
  docker compose up -d --wait --no-recreate postgres keycloak
  npm exec --prefix web --no -- playwright install --only-shell chromium
  # Spikes are frozen Phase 0 proofs kept for reference (docs/plan/parallel-lanes.md).
  # Suite=All holds the tests too slow for every pull request, e.g. the two-host crash proof (#151).
  dotnet test src/EgxGenesis.slnx --filter "FullyQualifiedName!~.Spikes.&Suite!=All"
fi
npm test --prefix web
node --test scripts/tests/*.test.mjs
