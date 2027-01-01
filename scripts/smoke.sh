#!/usr/bin/env bash
# Smoke-test the local stack: PostgreSQL accepts connections, Keycloak, ClamAV and Mayan serve.
set -euo pipefail
cd "$(dirname "$0")/.."

# Its own project: the cleanup below deletes volumes and must never reach the development data.
export COMPOSE_PROJECT_NAME=egx-smoke MAYAN_ADMIN_PASSWORD=mayan-admin-dev-only
trap 'docker compose down -v' EXIT
sh docker/mayan/fetch-models.sh
# The one-shot jobs run on their own: `up --wait` reports a finished container as a failure.
docker compose up -d --wait postgres keycloak seaweedfs clamav mailpit mayan-postgres mayan-redis mayan
docker compose run --rm -T seaweedfs-init
docker compose run --rm -T mayan-setup

docker compose exec -T postgres pg_isready -U "${POSTGRES_USER:-egx}"
curl -fsS -o /dev/null http://localhost:8080/realms/master
docker compose exec -T clamav /usr/local/bin/clamdcheck.sh
curl -fsS -o /dev/null http://127.0.0.1:8001/api/v4/project/
echo "smoke: postgres, keycloak, clamav and mayan are up"
