#!/usr/bin/env bash
# Run the tests. Called by CI and developers alike (ADR-0039).
#   scripts/test.sh        fast suite: everything except the Phase 0 spikes
#   scripts/test.sh --all  adds the Phase 0 spikes (CI runs this on main)
set -euo pipefail
cd "$(dirname "$0")/.."
mode=${1:-}

if [[ "$mode" == "--all" ]]; then
  # The spikes need Keycloak (P2, ADR-0014), ClamAV (P10, ADR-0028) and a browser (P2, P4, P9).
  # openbao serves the Suite=All Data Source proof (#246); it is dev-mode only.
  docker compose --profile openbao up -d --wait --no-recreate postgres keycloak clamav openbao
  npm exec --prefix web --no -- playwright install --only-shell chromium
  npm run build --prefix web
  node --test web/tests/offline-browser-check.mjs web/tests/csp.mjs web/tests/formio-bundles.mjs web/tests/language-switch.mjs web/tests/a11y.mjs web/tests/runtime-shell.mjs web/tests/production-build.mjs web/tests/report-authoring.mjs
else
  # The fast suite includes Keycloak login tests and the real Elsa Studio Chromium proof (#65).
  docker compose up -d --wait --no-recreate postgres keycloak
  npm exec --prefix web --no -- playwright install --only-shell chromium
fi

# DBA bootstrap once per database with throwaway dev passwords (never committed as SQL literals).
# An array, not "set -- $@": the script's own arguments (--all) must not reach psql.
verifiers=()
for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
  verifiers+=(-v "${role}_verifier=egx-$(printf '%s' "$role" | tr '_' '-')-dev-only")
done
docker compose exec -T postgres psql -U "${POSTGRES_USER:-egx}" -d "${POSTGRES_DB:-egx_genesis}" \
  -v ON_ERROR_STOP=1 "${verifiers[@]}" -f - < docker/postgres/bootstrap.sql

if [[ "$mode" == "--all" ]]; then
  # Suite=Drill starts a three-node Patroni cluster; the nightly drill job runs it (#227).
  dotnet test src/EgxGenesis.slnx --filter "Suite!=Drill"
else
  # Spikes are frozen Phase 0 proofs kept for reference (docs/plan/parallel-lanes.md).
  # Suite=All holds the tests too slow for every pull request, e.g. the two-host crash proof (#151).
  dotnet test src/EgxGenesis.slnx --filter "FullyQualifiedName!~.Spikes.&Suite!=All&Suite!=Drill"
fi
npm test --prefix web
node --test web/tests/formio-offline.mjs web/tests/report-authoring.mjs
node --test scripts/tests/*.test.mjs
bash scripts/tests/studio-route.sh
