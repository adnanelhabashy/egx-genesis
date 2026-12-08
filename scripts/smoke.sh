#!/usr/bin/env bash
# Smoke-test the local stack: PostgreSQL accepts connections, Keycloak and ClamAV serve.
set -euo pipefail
cd "$(dirname "$0")/.."

docker compose up -d --wait
trap 'docker compose down -v' EXIT

docker compose exec -T postgres pg_isready -U "${POSTGRES_USER:-egx}"
curl -fsS -o /dev/null http://localhost:8080/realms/master
docker compose exec -T clamav /usr/local/bin/clamdcheck.sh
echo "smoke: postgres, keycloak and clamav are up"
