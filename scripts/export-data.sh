#!/usr/bin/env bash
# Pack this machine's test data for scripts/install.sh --data on another machine.
#   scripts/export-data.sh      writes out/egx-data-bundle.tar
# Stop scripts/start-all.sh first. The bundle holds test accounts, documents and keys:
# hand it over privately, never commit or publish it.
set -euo pipefail
cd "$(dirname "$0")/.."
export MAYAN_ADMIN_PASSWORD=mayan-admin-dev-only MSYS_NO_PATHCONV=1
dc() { docker compose -f compose.yml -f docker/compose.local.yml "$@"; }

if curl -ks -o /dev/null --max-time 2 https://127.0.0.1:5235/; then
  echo "Genesis is still running. Stop it first, so the copy is consistent." >&2
  exit 1
fi
work=$(mktemp -d)
dc up -d --wait postgres mayan-postgres
dc stop mayan seaweedfs keycloak
for db in keycloak egx_genesis_try; do
  dc exec -T postgres pg_dump -U egx -Fc "$db" > "$work/$db.dump"
done
dc exec -T mayan-postgres pg_dump -U mayan -Fc mayan > "$work/mayan.dump"
dc run --rm --no-deps -T --entrypoint tar seaweedfs -czf - -C /data . > "$work/seaweedfs.tgz"
dc run --rm --no-deps -T --entrypoint tar mayan -czf - -C /var/lib/mayan . > "$work/mayan-media.tgz"
cp out/try-it/dev-keys.env "$work/"
mkdir -p out
tar -cf - -C "$work" . > out/egx-data-bundle.tar
echo "Wrote out/egx-data-bundle.tar ($(du -h out/egx-data-bundle.tar | cut -f1)). Run scripts/start-all.sh to start again."
