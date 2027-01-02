#!/usr/bin/env bash
# Start the whole system: Genesis, Mayan (Genesis Documents), test mail and their stores.
#   scripts/start-all.sh          Ctrl+C stops the Genesis apps; containers keep running
# Development and demos only: every password here is a public throwaway value.
set -euo pipefail
cd "$(dirname "$0")/.."

export MAYAN_ADMIN_PASSWORD=mayan-admin-dev-only
dc() { docker compose -f compose.yml -f docker/compose.local.yml "$@"; }

echo "Containers"
sh docker/mayan/fetch-models.sh
dc up -d --wait postgres keycloak seaweedfs clamav mailpit mayan-postgres mayan-redis mayan
dc run --rm -T seaweedfs-init
dc run --rm -T mayan-setup

# Invitation e-mails (Partner users) go to the local test inbox.
MSYS_NO_PATHCONV=1 dc exec -T keycloak /opt/keycloak/bin/kcadm.sh update realms/egx-genesis \
  --no-config --server http://localhost:8080 --realm master --user admin --password admin-dev-only \
  -s smtpServer.host=mailpit -s smtpServer.port=1025 -s smtpServer.from=noreply@egx.example

# sara.adel is the Mayan administrator on a developer machine. Sign-in matches the e-mail.
dc exec -T mayan sh -c 'DJANGO_SETTINGS_MODULE=mayan.settings.production PYTHONPATH=/opt/egx-overlay /opt/mayan-edms/bin/django-admin shell -c "
from django.contrib.auth import get_user_model
U = get_user_model()
u = U.objects.filter(email__iexact=\"sara.adel@egx.example\").first() or U.objects.create_user(\"sara.adel\", \"sara.adel@egx.example\")
u.is_superuser = u.is_staff = True
u.save()
"' > /dev/null

mkdir -p out/try-it
keys=out/try-it/dev-keys.env   # keep this file: stored data is sealed with these keys
if [[ ! -f $keys ]]; then
  for k in Secrets__SignatureImageKey Secrets__EmailDesigner__DeliveryKey Secrets__EmailApproval__TotpKey; do
    echo "export $k=$(openssl rand -base64 32)"
  done > "$keys"
fi
. "$keys"

MSYS_NO_PATHCONV=1 dc run --rm --no-deps -T --entrypoint cat mayan-setup /run/egx/mayan/service-token > out/try-it/mayan-token
token_file="$PWD/out/try-it/mayan-token"
if command -v cygpath > /dev/null; then token_file=$(cygpath -m "$token_file"); fi

export Mayan__BaseUrl=http://127.0.0.1:8001 Mayan__Username=genesis-service Mayan__SourceId=1 Mayan__OcrLanguage=ara+eng
export Mayan__TokenFile="$token_file"
export Outbox__RelayHost=127.0.0.1 Outbox__RelayPort=1025 Outbox__FromAddress=genesis@egx.local
export EmailApproval__BaseUrl='https://{slug}.dev.localhost:5235'
export DOTNET_gcServer=0   # smaller memory use per host process

cat <<TEXT
Genesis Documents (Mayan): http://127.0.0.1:8001/
Test mail inbox:           http://127.0.0.1:8025/
TEXT
exec scripts/try-it.sh "$@"
