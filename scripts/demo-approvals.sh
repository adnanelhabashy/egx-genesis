#!/usr/bin/env bash
# Seed the demo Application "Purchase approvals" (slug approvals) into the try-it database:
# four users (submitter, rev1, rev2, decider), Forms, role permissions and a looping approval
# Workflow, all as Drafts. Sara then publishes them on the Review screen (see the printed steps).
# Needs try-it's Postgres and Keycloak running. Safe to run again.
set -euo pipefail
cd "$(dirname "$0")/.."
sql=$(node scripts/lib/demo-approvals.mjs)
docker compose exec -T postgres psql -U "${POSTGRES_USER:-egx}" -d egx_genesis_try -v ON_ERROR_STOP=1 -q <<<"$sql"
cat <<'TEXT'
Demo seeded. Now: sign in as Sara at https://dev.localhost:5235/review?application=approvals and press Publish.
Users (username / password):
  demo.submitter / submitter-dev-only    demo.rev1 / rev1-dev-only
  demo.rev2      / rev2-dev-only         demo.decider / decider-dev-only
TEXT
