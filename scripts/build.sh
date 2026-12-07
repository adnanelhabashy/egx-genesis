#!/usr/bin/env bash
# Build everything. Called by CI and developers alike (ADR-0039).
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet build src/EgxGenesis.slnx
npm ci --prefix web
npm run build --prefix web
