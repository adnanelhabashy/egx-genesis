#!/usr/bin/env bash
# Run the whole system on this machine for manual testing (docs/testing/).
#   scripts/try-it.sh          start; Ctrl+C stops it
#   scripts/try-it.sh --reset  start with an empty test database
# It uses its own database, egx_genesis_try, so the automated tests never touch your test data.
# --skip-build uses the binaries and web/dist already built by scripts/build.sh.
# --keep prints the running stack as DISCLOSURE_STACK <json> once ready (#75).
set -euo pipefail
cd "$(dirname "$0")/.."
root=$(pwd)
db=egx_genesis_try
reset=0
keep=0
skip_build=0
for arg in "$@"; do
  case "$arg" in
    --reset) reset=1 ;;
    --keep) keep=1 ;;
    --skip-build) skip_build=1 ;;
    *) echo "Unknown option: $arg" >&2; exit 2 ;;
  esac
done
psql() { docker compose exec -T postgres psql -U "${POSTGRES_USER:-egx}" -v ON_ERROR_STOP=1 -q "$@"; }

for port in 5235 5237; do
  if curl -ks -o /dev/null --max-time 2 "https://127.0.0.1:$port/"; then
    echo "Port $port is already in use. Close the program that uses it, then start again." >&2
    exit 1
  fi
done

echo "1/4 Database and login server"
docker compose up -d --wait --no-recreate postgres keycloak seaweedfs clamav
# Keycloak imports the realm only on first boot; converge the directory client and manager on re-runs (#270).
directory_secret=egx-directory-dev-only
manager_id=$(DIRECTORY_CLIENT_SECRET="$directory_secret" node scripts/lib/ensure-dev-directory.mjs)
if (( reset )); then
  psql -d postgres -c "DROP DATABASE IF EXISTS $db WITH (FORCE)"
fi
if [[ -z "$(psql -d postgres -Atc "SELECT 1 FROM pg_database WHERE datname = '$db'")" ]]; then
  psql -d postgres -c "CREATE DATABASE $db"
fi
bootstrap_args=()
for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
  bootstrap_args+=(-v "${role}_verifier=egx-$(printf '%s' "$role" | tr '_' '-')-dev-only")
done
psql -d "$db" "${bootstrap_args[@]}" -f - < docker/postgres/bootstrap.sql > /dev/null

if (( skip_build == 0 )); then
  echo "2/4 Build"
  # npm writes node_modules/.package-lock.json on install; an older one means the lock file moved on.
  [[ web/node_modules/.package-lock.json -nt web/package-lock.json ]] || npm ci --prefix web
  npm run build --prefix web > /dev/null
  dotnet build src/EgxGenesis.slnx -v quiet -nologo
fi

export ASPNETCORE_ENVIRONMENT=Development
for module in Access Applications Records Workflows Audit; do
  low=$(echo "$module" | tr '[:upper:]' '[:lower:]')
  export "${module}__ConnectionString=Host=127.0.0.1;Port=5432;Username=egx_$low;Password=egx-$low-dev-only;Database=$db"
done
export Applications__AppConnectionString="Host=127.0.0.1;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=$db"
export Endpoints__ConnectionString="Host=127.0.0.1;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=$db"
export Endpoints__RetentionConnectionString="Host=127.0.0.1;Port=5432;Username=egx_retention;Password=egx-retention-dev-only;Database=$db"
# Every module the Api's appsettings point at the test database must point here instead.
export Reporting__ConnectionString="Host=127.0.0.1;Port=5432;Username=egx_reporting;Password=egx-reporting-dev-only;Database=$db"
export OutageNotices__ConnectionString="Host=127.0.0.1;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=$db"
export Integrations__ConnectionString="Host=127.0.0.1;Port=5432;Username=egx_integrations;Password=egx-integrations-dev-only;Database=$db"
# #246 / #97: the Worker resolves Data Source secrets from the dev-mode OpenBao container.
export Integrations__OpenBao__Url=http://127.0.0.1:8200 Integrations__OpenBao__Token=openbao-dev-only
export Directory__KeycloakAdminUrl=http://127.0.0.1:8080 Directory__Realm=egx-genesis
# #245: Personal API Tokens check the user's Keycloak enabled state and roles; the dev realm's
# read-only egx-user-status service account backs the cache and the admin-event listener.
export Keycloak__AdminBaseUrl=http://127.0.0.1:8080 Keycloak__AdminRealm=egx-genesis
export Keycloak__AdminClientId=egx-user-status Keycloak__AdminClientSecret=egx-user-status-dev-only
# .NET on Windows tries ::1 first for localhost and waits ~20 s, longer than the Keycloak admin client's 10 s.
export Auth__Authority=http://127.0.0.1:8080/realms/egx-genesis
export Platform__InternalClient__ClientId=platform-internal Platform__InternalClient__ClientSecret=platform-internal-dev-only
export Platform__RuntimeAudience=egx-api Platform__WorkerUrl=http://127.0.0.1:5238
export Audit__ReaderConnectionString="Host=127.0.0.1;Port=5432;Username=egx_audit_reader;Password=egx-audit-reader-dev-only;Database=$db"
# Attachments (#79): the file store (SeaweedFS) and the virus scanner (ClamAV) from compose.yml. The worker only runs the scan job when the endpoint is set.
export Attachments__Endpoint=http://127.0.0.1:8333 Attachments__ClamAvHost=127.0.0.1 Attachments__ClamAvPort=3310
# SeaweedFS refuses unsigned requests; the Worker has no dev default for these (the Api does).
export Attachments__AccessKey=egx-attachments-dev-only Attachments__SecretKey=egx-attachments-dev-secret

echo "3/4 Workflow tables"
dll() { echo "$root/src/EgxGenesis.$1/bin/Debug/net10.0/EgxGenesis.$1.dll"; }
logs="$root/out/try-it"
mkdir -p "$logs"
dotnet "$(dll Worker)" migrate --Workflows:RuntimeRole=egx_workflows \
  --Migrations:Directory="$root/docker/postgres/migrations" \
  "--Migrations:ConnectionString=Host=127.0.0.1;Port=5432;Username=egx_deploy;Password=egx-deploy-dev-only;Database=$db" \
  "--Workflows:ConnectionString=Host=127.0.0.1;Port=5432;Username=${POSTGRES_USER:-egx};Password=${POSTGRES_PASSWORD:-egx-dev-only};Database=$db" \
  > "$logs/migrate.log" 2>&1 || { tail -20 "$logs/migrate.log" >&2; exit 1; }
psql -d "$db" < docker/postgres/dev-seeds.sql > /dev/null
psql -d "$db" -c "INSERT INTO access.application_memberships (application_id, user_id) SELECT id, '$manager_id' FROM applications.applications WHERE slug = 'hr' ON CONFLICT DO NOTHING" > /dev/null

# Walkthrough state for checkpoint-01 (#174): Amira's Creator Membership, plus a "viewer"
# RolePermissions Draft and its role grant. Publishing the Form publishes that Draft too,
# materialising the Form permission so runtime.html opens. Application data proper comes
# from the API; this only bootstraps the manual walkthrough.
psql -d "$db" > /dev/null <<'SQL'
INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
SELECT id, '5eed0000-0000-4000-8000-000000000101', true, false
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, user_id) DO UPDATE SET creator = true, reviewer = false;

INSERT INTO access.application_roles (application_id, role_name)
SELECT id, 'viewer' FROM applications.applications WHERE slug = 'hr'
ON CONFLICT DO NOTHING;

INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
SELECT id, 'viewer', 'user', '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT DO NOTHING;

INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'RolePermissions', 'viewer',
       '{"permissions":[{"action":"view","entity":"Form"}]}'::jsonb,
       '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;
SQL

# Walkthrough state for checkpoint-02 (#178): the Disclosure Drafts Sara publishes at C0, the
# Elsa Workflow Draft they pin, and the Memberships and Roles the two review users act with.
psql -d "$db" -v manager_id="$manager_id" -f - < docker/postgres/try-it-checkpoint-02.sql > /dev/null

echo "4/4 Start"
pids=()
cert_dir=""
cleanup() {
  trap - EXIT TERM INT
  kill "${pids[@]}" 2>/dev/null || true
  wait "${pids[@]}" 2>/dev/null || true
  if [[ -n "$cert_dir" ]]; then rm -rf "$cert_dir"; fi
}
trap cleanup EXIT
trap 'exit 0' TERM INT
if [[ "$(uname -s)" == Linux ]]; then
  # Elsa Studio calls its own /elsa/api over HTTPS and the Api calls StudioHost over HTTPS.
  # On Windows the dev certificate is trusted from the store; on Linux the SDK dev certificate
  # has no OS trust store entry, so give the stack a local CA for its Application host names.
  command -v openssl >/dev/null 2>&1 || { echo "openssl is required to start the HTTPS dev stack on Linux." >&2; exit 1; }
  cert_dir=$(mktemp -d)
  openssl req -x509 -newkey rsa:2048 -nodes -keyout "$cert_dir/ca.key" -out "$cert_dir/ca.pem" \
    -days 1 -subj "/CN=EGX dev CA" -addext "basicConstraints=critical,CA:TRUE" \
    -addext "keyUsage=critical,keyCertSign" >/dev/null 2>&1
  openssl req -newkey rsa:2048 -nodes -keyout "$cert_dir/server.key" -out "$cert_dir/server.csr" \
    -subj "/CN=dev.localhost" >/dev/null 2>&1
  printf '%s\n' 'subjectAltName=DNS:localhost,DNS:dev.localhost,DNS:*.dev.localhost,IP:127.0.0.1' \
    'extendedKeyUsage=serverAuth' > "$cert_dir/server.ext"
  openssl x509 -req -in "$cert_dir/server.csr" -CA "$cert_dir/ca.pem" -CAkey "$cert_dir/ca.key" \
    -CAcreateserial -out "$cert_dir/server.pem" -days 1 -extfile "$cert_dir/server.ext" >/dev/null 2>&1
  export ASPNETCORE_Kestrel__Certificates__Default__Path="${cert_dir:-}/server.pem" ASPNETCORE_Kestrel__Certificates__Default__KeyPath="${cert_dir:-}/server.key" SSL_CERT_FILE="${cert_dir:-}/ca.pem"
fi
start() { # name, extra arguments
  # bash rejects '-' in export names; env passes Secrets__directory-client-secret to .NET (#166).
  (cd "src/EgxGenesis.$1" && exec env "Secrets__directory-client-secret=$directory_secret" dotnet "$(dll "$1")" "${@:2}") > "$logs/$1.log" 2>&1 &
  pids+=($!)
}
# Only the Worker may create Managed Tables (#98), so only it gets this connection.
start Worker --Workflows:ListenUrl=http://127.0.0.1:5238 \
  "--Platform:DdlConnectionString=Host=127.0.0.1;Port=5432;Username=egx_ddl;Password=egx-ddl-dev-only;Database=$db"
start StudioHost
start Api --urls https://127.0.0.1:5235
for check in https://127.0.0.1:5235 https://127.0.0.1:5237 http://127.0.0.1:5238; do
  for attempt in $(seq 60); do
    curl -kfs -o /dev/null --max-time 2 "$check/healthz" && break
    if [[ $attempt == 60 ]]; then echo "$check did not start. Read the logs in $logs" >&2; exit 1; fi
    sleep 1
  done
done

cat <<TEXT

Ready.
  Application:  https://hr.dev.localhost:5235/
  Form Studio:  https://dev.localhost:5235/studio.html?application=hr
  Elsa Studio:  https://hr.dev.localhost:5237/workflows/definitions
  Logs:         $logs
Press Ctrl+C to stop.
TEXT
if (( keep )); then
  ca_json=""
  if [[ -n "${cert_dir:-}" ]]; then ca_json=",\"caFile\":\"$cert_dir/ca.pem\""; fi
  printf 'DISCLOSURE_STACK {"studioUrl":"https://dev.localhost:5235/studio/","runtimeUrl":"https://disclosure.dev.localhost:5235/runtime.html","keycloakUrl":"http://127.0.0.1:8080","realm":"egx-genesis"%s}\n' "$ca_json"
fi
wait
