#!/usr/bin/env bash
# One-time setup on a new developer machine, then start everything.
#   scripts/install.sh                              fresh system with the built-in test data
#   scripts/install.sh --data egx-data-bundle.tar   also restore data made by scripts/export-data.sh
# Later starts: scripts/start-all.sh
set -euo pipefail
here=$PWD
cd "$(dirname "$0")/.."

bundle=""
if [[ "${1:-}" == --data ]]; then
  bundle=${2:?--data needs the bundle file}
  [[ $bundle == /* || $bundle == ?:* ]] || bundle="$here/$bundle"
  [[ -f $bundle ]] || { echo "No such file: $bundle" >&2; exit 2; }
elif [[ $# -gt 0 ]]; then
  echo "Usage: scripts/install.sh [--data egx-data-bundle.tar]" >&2; exit 2
fi

echo "Checking tools"
missing=0
need() { command -v "$1" > /dev/null 2>&1 || { echo "  missing: $1 ($2)" >&2; missing=1; }; }
need docker "Docker Engine or Docker Desktop"
need dotnet ".NET 10 SDK"
need node "Node.js 24"
need npm "comes with Node.js"
need openssl "comes with Git for Windows"
need curl "comes with Git for Windows"
(( missing == 0 )) || exit 1
docker compose version > /dev/null || { echo "  'docker compose' does not work." >&2; exit 1; }
docker info > /dev/null 2>&1 || { echo "  Docker is not running. Start it, then run this again." >&2; exit 1; }
dotnet --list-sdks | grep -q '^10\.' || { echo "  The .NET 10 SDK is required." >&2; exit 1; }
node -e 'process.exit(Number(process.versions.node.split(".")[0]) >= 22 ? 0 : 1)' || { echo "  Node.js 22 or newer is required." >&2; exit 1; }

echo "Trusting the local HTTPS certificate (answer Yes if Windows asks)"
dotnet dev-certs https --trust || echo "  Not trusted: the browser will show a certificate warning."

if [[ -n $bundle ]]; then
  project=${COMPOSE_PROJECT_NAME:-egx-genesis}
  if [[ -n "$(docker volume ls -q -f "name=^${project}_postgres-data$")" ]]; then
    echo "This machine already has EGX Genesis data. Restoring would overwrite it, so nothing was changed." >&2
    echo "docs/install-and-test.md, section 'Start over', says how to remove it first." >&2
    exit 1
  fi
  echo "Restoring data"
  export MAYAN_ADMIN_PASSWORD=mayan-admin-dev-only
  dc() { docker compose -f compose.yml -f docker/compose.local.yml "$@"; }
  work=$(mktemp -d)
  tar -xf - -C "$work" < "$bundle"
  dc up -d --wait postgres mayan-postgres
  for db in keycloak egx_genesis_try; do
    dc exec -T postgres pg_restore -U egx -d postgres --clean --if-exists --create --exit-on-error < "$work/$db.dump"
  done
  dc exec -T mayan-postgres pg_restore -U mayan -d postgres --clean --if-exists --create --exit-on-error < "$work/mayan.dump"
  MSYS_NO_PATHCONV=1 dc run --rm --no-deps -T --entrypoint tar seaweedfs -xzf - -C /data < "$work/seaweedfs.tgz"
  MSYS_NO_PATHCONV=1 dc run --rm --no-deps -T --entrypoint tar mayan -xzf - -C /var/lib/mayan < "$work/mayan-media.tgz"
  mkdir -p out/try-it
  cp "$work/dev-keys.env" out/try-it/dev-keys.env
  echo "Data restored. Temporary copy is in $work"
fi

exec scripts/start-all.sh
