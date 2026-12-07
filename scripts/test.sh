#!/usr/bin/env bash
# Run all tests. Called by CI and developers alike (ADR-0039).
set -euo pipefail
cd "$(dirname "$0")/.."

# The Phase 0 spikes run against PostgreSQL.
docker compose up -d --wait postgres

dotnet test src/EgxGenesis.slnx
npm test --prefix web
