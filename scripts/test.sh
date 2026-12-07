#!/usr/bin/env bash
# Run all tests. Called by CI and developers alike (ADR-0039).
set -euo pipefail
cd "$(dirname "$0")/.."

# The RLS isolation tests (ADR-0005, P6) run against the real PostgreSQL.
docker compose up -d --wait postgres

dotnet test src/EgxGenesis.slnx
npm test --prefix web
