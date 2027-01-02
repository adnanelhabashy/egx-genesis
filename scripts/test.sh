#!/usr/bin/env bash
# Run the tests. Called by CI and developers alike (ADR-0039).
#   scripts/test.sh        fast suite: everything except the Phase 0 spikes
#   scripts/test.sh --all  adds the Phase 0 spikes (CI runs this on main)
# CI runs the two halves on separate machines (#558); without these options both run:
#   --only dotnet|web      the .NET tests, or the web, browser and script tests
#   --shard 2/4            one part of the .NET tests (scripts/lib/test-shards.mjs)
#   --shard web            only the .NET tests that use web/
set -euo pipefail
cd "$(dirname "$0")/.."
mode="" only="" shard=""
while (($#)); do
  case "$1" in
    --all) mode=--all; shift ;;
    --only) only=${2:-}; [[ "$only" == dotnet || "$only" == web ]] || { echo "test.sh: --only dotnet|web" >&2; exit 2; }; shift 2 ;;
    --shard) shard=${2:-}; [[ -n "$shard" ]] || { echo "test.sh: --shard needs a part" >&2; exit 2; }; shift 2 ;;
    *) echo "test.sh: unknown option $1" >&2; exit 2 ;;
  esac
done
shard_filter=""
if [[ -n "$shard" ]]; then shard_filter=$(node scripts/lib/test-shards.mjs "$shard"); fi

if [[ "$mode" == "--all" ]]; then
  # The spikes need Keycloak (P2, ADR-0014), ClamAV (P10, ADR-0028) and a browser (P2, P4, P9).
  # openbao serves the Suite=All Data Source proof (#246); it is dev-mode only.
  docker compose --profile openbao up -d --wait --no-recreate postgres keycloak clamav openbao
  npm exec --prefix web --no -- playwright install --only-shell chromium
fi
if [[ "$mode" == "--all" && "$only" != dotnet ]]; then
  npm run build --prefix web
  node --test web/tests/offline-browser-check.mjs web/tests/csp.mjs web/tests/formio-bundles.mjs web/tests/language-switch.mjs web/tests/a11y.mjs web/tests/runtime-shell.mjs web/tests/production-build.mjs web/tests/report-authoring.mjs
  node --test web/tests/lookup-secrets.mjs
  # #75: the Disclosure browser proof runs against the built dev stack, only in the slow suite.
  if [[ -z "${EGX_DISCLOSURE_STACK:-}" ]]; then
    disclosure_log=$(mktemp)
    stack_pid=""
    cleanup_disclosure_stack() {
      if [[ -n "$stack_pid" ]]; then
        kill "$stack_pid" 2>/dev/null || true
        wait "$stack_pid" 2>/dev/null || true
      fi
      rm -f "$disclosure_log"
    }
    trap cleanup_disclosure_stack EXIT
    node scripts/lib/disclosure-stack.mjs > "$disclosure_log" 2>&1 &
    stack_pid=$!
    for attempt in $(seq 300); do
      if grep -q '^DISCLOSURE_STACK ' "$disclosure_log"; then break; fi
      if ! kill -0 "$stack_pid" 2>/dev/null; then
        cat "$disclosure_log" >&2
        echo "The Disclosure dev stack exited before it was ready." >&2
        exit 1
      fi
      sleep 1
    done
    if ! grep -q '^DISCLOSURE_STACK ' "$disclosure_log"; then
      cat "$disclosure_log" >&2
      echo "The Disclosure dev stack was not ready after 300 seconds." >&2
      exit 1
    fi
    EGX_DISCLOSURE_STACK=$(sed -n 's/^DISCLOSURE_STACK //p' "$disclosure_log" | tail -1)
    export EGX_DISCLOSURE_STACK
  fi
  echo "$EGX_DISCLOSURE_STACK" | node --test web/tests/disclosure-flow.mjs
  echo "$EGX_DISCLOSURE_STACK" | node --test web/tests/partner-disclosure.mjs
  echo "$EGX_DISCLOSURE_STACK" | node --test web/tests/api-demo.mjs
  if [[ -n "${stack_pid:-}" ]]; then
    cleanup_disclosure_stack
    trap - EXIT
  fi
fi
if [[ "$mode" != "--all" ]]; then
  # The fast suite includes Keycloak login tests and the real Elsa Studio Chromium proof (#65).
  docker compose up -d --wait --no-recreate postgres keycloak
  npm exec --prefix web --no -- playwright install --only-shell chromium
fi

# Verify the per-environment Keycloak realm template renders, imports and enforces all policies (#222).
if [[ "$only" != dotnet ]]; then
  (
    tmp_realm=$(mktemp)
    trap 'rm -f "$tmp_realm"' EXIT
    set -a
    . deploy/keycloak/test.env
    set +a
    sh deploy/keycloak/render.sh > "$tmp_realm"
    bash deploy/keycloak/verify.sh --realm-file "$tmp_realm"
  )
fi

# DBA bootstrap once per database with throwaway dev passwords (never committed as SQL literals).
# An array, not "set -- $@": the script's own arguments (--all) must not reach psql.
verifiers=()
for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
  verifiers+=(-v "${role}_verifier=egx-$(printf '%s' "$role" | tr '_' '-')-dev-only")
done
docker compose exec -T postgres psql -U "${POSTGRES_USER:-egx}" -d "${POSTGRES_DB:-egx_genesis}" \
  -v ON_ERROR_STOP=1 "${verifiers[@]}" -f - < docker/postgres/bootstrap.sql
# Email schema privileges (T24/#136): a fresh bootstrap must leave the runtime roles able to use it.
docker compose exec -T postgres psql -U "${POSTGRES_USER:-egx}" -d "${POSTGRES_DB:-egx_genesis}" \
  -v ON_ERROR_STOP=1 -c "DO \$\$ BEGIN IF NOT (has_schema_privilege('egx_audit','email','usage') AND has_schema_privilege('egx_workflows','email','usage')) THEN RAISE EXCEPTION 'email schema USAGE missing for runtime roles'; END IF; END \$\$;"

if [[ "$only" != web ]]; then
  if [[ "$mode" == "--all" ]]; then
    # Suite=Drill starts a three-node Patroni cluster; the nightly drill job runs it (#227).
    filter="Suite!=Drill"
    # The normal console names every test, so the job log shows which slow proofs ran (#107).
    logger=(--logger "console;verbosity=normal")
  else
    # Spikes are frozen Phase 0 proofs kept for reference (docs/plan/parallel-lanes.md).
    # Suite=All holds the tests too slow for every pull request, e.g. the two-host crash proof (#151).
    filter="FullyQualifiedName!~.Spikes.&Suite!=All&Suite!=Drill&FullyQualifiedName!~BuildersDemoTests"
    logger=(--logger "console;verbosity=minimal")
  fi
  dotnet test src/EgxGenesis.slnx --filter "${shard_filter:+($shard_filter)&}($filter)" "${logger[@]}"
fi
if [[ "$only" != dotnet ]]; then
  npm test --prefix web
  node --test web/tests/formio-offline.mjs web/tests/report-authoring.mjs
  node --test scripts/tests/*.test.mjs
  bash scripts/tests/studio-route.sh
fi
