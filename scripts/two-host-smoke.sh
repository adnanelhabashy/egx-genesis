#!/usr/bin/env bash
# Proves the two-host topology on one Docker engine (ADR-0044, issue #62):
#
#   1. two identical Compose stacks serve traffic through the health-checked load balancer
#   2. traffic moves to the survivor when one host is killed
#   3. scripts/deploy.sh drains, deploys, health-checks and continues host by host, and no
#      request fails while it runs
#   4. running the deploy again changes nothing
#
# The two "hosts" are two Compose projects on one engine, and the deploy scripts run in their
# local transport. Everything else — the stack, the load balancer configuration, the deploy
# scripts — is the deployed artefact. CI runs this script; developers can run it locally.
set -euo pipefail
cd "$(dirname "$0")/.."
repo=$PWD

lb_port=${LB_PORT:-18080}
socket=/tmp/egx-haproxy-admin.sock
work=$(mktemp -d)
project="egx-proof-$$"
database="$project-postgres"
export EGX_LB_CONTAINER="$project-lb"
load_pid=""
sample_pid=""

log() { printf '\n== %s\n' "$*"; }
fail() { printf 'FAIL: %s\n' "$*" >&2; exit 1; }

cleanup() {
    local status=$?
    load_stop
    sample_stop
    if (( status != 0 )); then
        # A CI failure has to be readable from the log alone.
        printf '\n--- container logs ---\n' >&2
        for name in h1 h2; do
            [[ -f $work/$name.env ]] || continue
            host "$name" logs --no-color --tail 40 >&2 2>&1 || true
        done
        docker logs --tail 40 "$EGX_LB_CONTAINER" >&2 2>&1 || true
        [[ ! -f $work/mayan.env ]] || mayan logs --no-color --tail 40 >&2 2>&1 || true
    fi
    docker rm -fv "$database" >/dev/null 2>&1 || true
    for name in h1 h2; do
        [[ -f $work/$name.env ]] || continue
        host "$name" down -v --remove-orphans >/dev/null 2>&1 || true
    done
    lb down --remove-orphans >/dev/null 2>&1 || true
    [[ ! -f $work/mayan.env ]] || mayan down -v --remove-orphans >/dev/null 2>&1 || true
    # nginx publishes the bundles as root, so only a container can delete them.
    docker run --rm --user 0 -v "$work/assets:/assets" --entrypoint sh \
        "$project/egx-genesis-runtime:local" -c 'rm -rf /assets/*' >/dev/null 2>&1 || true
    for image in api worker runtime studio; do
        docker image rm "$project/egx-genesis-$image:local" "$project/egx-genesis-$image:proof2" >/dev/null 2>&1 || true
    done
    rm -rf "$work"
    exit "$status"
}
trap cleanup EXIT

# --- load balancer ---------------------------------------------------------------------------

# The admin socket only exists once HAProxy has started, so a poll before that is not an error:
# the callers treat an empty answer as "not ready yet".
lb_admin() {
    printf '%s\n' "$1" | docker exec -i "$EGX_LB_CONTAINER" socat -T1 stdio "UNIX-CONNECT:$socket" || true
}

# "<backend>/<server> <status>" for every server; the deploy script reads the same file.
lb_status() {
    lb_admin "show stat" | awk -F, -f "$repo/deploy/lb/stat.awk"
}

wait_for_status() {  # wait_for_status <expected> <seconds> [server]
    local expected=$1 seconds=$2 server=${3:-}
    local deadline=$(( SECONDS + seconds )) rows
    while true; do
        rows=$(lb_status)
        if [[ -n $server ]]; then rows=$(grep "^$server " <<< "$rows" || true); fi
        if [[ -n $rows ]] && awk -v expected="$expected" '$2 != expected { exit 1 }' <<< "$rows"; then
            return 0
        fi
        (( SECONDS < deadline )) || fail "the load balancer never reported ${server:-every server} as $expected: $rows"
        sleep 1
    done
}

# --- traffic ---------------------------------------------------------------------------------

# request <path> prints "<status> <host that answered>".
request() {
    local headers status served
    headers=$(curl -s -D - -o /dev/null --max-time 5 "http://127.0.0.1:$lb_port$1") || {
        printf '000 -\n'
        return
    }
    status=$(awk 'NR == 1 { print $2 }' <<< "$headers")
    served=$(awk 'tolower($1) == "x-egx-served-by:" { print $2 }' <<< "$headers" | tr -d '\r')
    printf '%s %s\n' "${status:-000}" "${served:--}"
}

# A loop that keeps hitting both backends and records every answer, so a failed request during
# a kill or a deploy cannot go unnoticed.
load_start() {
    : > "$1"
    rm -f "$work/load.stop"
    (
        while [[ ! -e $work/load.stop ]]; do
            request /healthz >> "$1"
            request /runtime/ >> "$1"
            request /studio/ >> "$1"
            sleep 0.05
        done
    ) &
    load_pid=$!
}

load_stop() {
    [[ -n $load_pid ]] || return 0
    touch "$work/load.stop"
    wait "$load_pid" 2>/dev/null || true
    load_pid=""
}

sample_start() {
    : > "$1"
    rm -f "$work/sample.stop"
    (
        while [[ ! -e $work/sample.stop ]]; do
            lb_status >> "$1"
            sleep 0.5
        done
    ) &
    sample_pid=$!
}

sample_stop() {
    [[ -n $sample_pid ]] || return 0
    touch "$work/sample.stop"
    wait "$sample_pid" 2>/dev/null || true
    sample_pid=""
}

assert_no_failures() {  # assert_no_failures <logfile> <what>
    local bad
    bad=$(grep -v '^200 ' "$1" || true)
    [[ -z $bad ]] || fail "$2: $(wc -l <<< "$bad") request(s) failed, first: $(head -1 <<< "$bad")"
}

assert_served_by_both_hosts() {  # assert_served_by_both_hosts <path>
    local answers
    answers=$(for _ in $(seq 20); do request "$1"; done)
    for host in h1 h2; do
        grep -q " $host\$" <<< "$answers" || fail "$1 was never served by $host: $answers"
    done
    grep -qv '^200 ' <<< "$answers" && fail "$1 answered something other than 200: $answers"
    return 0
}

# --- hosts -----------------------------------------------------------------------------------

# The two simulated hosts publish different ports, because they share one engine.
api_port() { case $1 in h1) echo 18081 ;; h2) echo 18082 ;; esac; }
runtime_port() { case $1 in h1) echo 18091 ;; h2) echo 18092 ;; esac; }
studio_port() { case $1 in h1) echo 18101 ;; h2) echo 18102 ;; esac; }

# Where the load balancer reaches each host, in the inventory format the deploy scripts use.
lb_hosts() {
    local name
    for name in h1 h2; do
        printf '%s=host.docker.internal:%s,host.docker.internal:%s,host.docker.internal:%s ' \
            "$name" "$(api_port "$name")" "$(runtime_port "$name")" "$(studio_port "$name")"
    done
}

write_host_env() {  # write_host_env <host> [image-tag]
    cat > "$work/$1.env" <<EOF
ASPNETCORE_ENVIRONMENT=Test
COMPOSE_PROFILES=studio
PLATFORM_DOMAIN=egx.test
ACCESS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_access;Password=egx-access-dev-only;Database=egx_genesis
APPLICATIONS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_applications;Password=egx-applications-dev-only;Database=egx_genesis
APPLICATIONS_APP_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=egx_genesis
OUTAGE_NOTICES_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=egx_genesis
ENDPOINTS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=egx_genesis
ENDPOINTS_RETENTION_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_retention;Password=egx-retention-dev-only;Database=egx_genesis
PLATFORM_DDL_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_ddl;Password=egx-ddl-dev-only;Database=egx_genesis
AUDIT_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_audit;Password=egx-audit-dev-only;Database=egx_genesis
AUDIT_READER_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_audit_reader;Password=egx-audit-reader-dev-only;Database=egx_genesis
RECORDS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_records;Password=egx-records-dev-only;Database=egx_genesis
REPORTING_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_reporting;Password=egx-reporting-dev-only;Database=egx_genesis
INTEGRATIONS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_integrations;Password=egx-integrations-dev-only;Database=egx_genesis
MIGRATIONS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_deploy;Password=egx-deploy-dev-only;Database=egx_genesis
MIGRATIONS_WORKFLOWS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx;Password=throwaway;Database=egx_genesis
WORKFLOWS_CONNECTION_STRING=Host=postgres;Port=5432;Username=egx_workflows;Password=egx-workflows-dev-only;Database=egx_genesis
AUTH_AUTHORITY=https://keycloak.egx.test/realms/egx-genesis
AUTH_CLIENT_ID=bff
AUTH_CLIENT_SECRET=throwaway-proof-only
AUTH_ADMIN_CLIENT_ID=egx-keycloak-admin
AUTH_ADMIN_CLIENT_SECRET=throwaway-proof-only
AUTH_MANAGE_USERS_CLIENT_ID=egx-manage-users
AUTH_MANAGE_USERS_CLIENT_SECRET=throwaway-proof-only
AUTH_KEYRING_DIR=${keyring_dir:-$work/keyring}
AUTH_KEYRING_CERTIFICATE_PASSWORD=throwaway
ATTACHMENTS_ACCESS_KEY=egx-attachments-proof
ATTACHMENTS_SECRET_KEY=$attachments_secret
SIGNATURE_IMAGE_KEY=$signature_key
EMAIL_DESIGNER_DELIVERY_KEY=$delivery_key
EMAIL_APPROVAL_BASE_URL=https://{slug}.egx.test
EMAIL_APPROVAL_TOTP_KEY=$totp_key
MAYAN_MODE=external
MAYAN_BASE_URL=http://mayan-proof:8000
MAYAN_TOKEN=$mayan_token
PLATFORM_INTERNAL_CLIENT_ID=platform-internal
PLATFORM_INTERNAL_CLIENT_SECRET=platform-internal-dev-only
PLATFORM_RUNTIME_AUDIENCE=egx-api
# Only this disposable stack trusts the entire test network. The load balancer must still
# discard forwarding supplied by callers outside its configured gateway sources.
EDGE_KNOWN_NETWORKS=0.0.0.0/0
EGX_ASSETS_DIR=$work/assets
EGX_BIND_ADDRESS=0.0.0.0
EGX_REGISTRY=$project
EGX_IMAGE_TAG=${2:-local}
API_PORT=$(api_port "$1")
RUNTIME_PORT=$(runtime_port "$1")
STUDIO_PORT=$(studio_port "$1")
EOF
}

host() {  # host <name> <compose command...>
    local name=$1
    shift
    docker compose --project-name "$project-$name" --env-file "$work/$name.env" -f deploy/compose.yml "$@"
}

mayan() {  # mayan <compose command...>
    docker compose --project-name "$project-mayan" --env-file "$work/mayan.env" \
        -f deploy/mayan/compose.yml -f deploy/mayan/standalone.yml "$@"
}

lb() {
    EGX_GATEWAY_SOURCES= EGX_STUDIO_ENABLED=true EGX_HOSTS="$(lb_hosts)" LB_PORT=$lb_port \
        docker compose --project-name "$project-lb" -f deploy/lb/compose.yml "$@"
}

deploy_local() {
    EGX_TRANSPORT=local EGX_LB_TRANSPORT=local EGX_ENV_DIR="$work" EGX_PROJECT_PREFIX="$project" EGX_PULL=0 "$@"
}

deploy() {
    EGX_HOSTS="$(lb_hosts)" deploy_local scripts/deploy.sh
}

# --- proof -----------------------------------------------------------------------------------

for tool in docker curl openssl; do
    command -v "$tool" >/dev/null || fail "$tool is required"
done

log "building the images"
# Attachments and signing (ADR-0059..0061). Generated once: both hosts share them, and a
# changed value would make a repeated deploy replace containers.
attachments_secret=$(openssl rand -hex 16) mayan_token=
signature_key=$(openssl rand -base64 32) delivery_key=$(openssl rand -base64 32) totp_key=$(openssl rand -base64 32)
cat > "$work/mayan.env" <<EOF
AUTH_AUTHORITY=https://keycloak.egx.test/realms/egx-genesis
MAYAN_PORT=0
MAYAN_S3_ACCESS_KEY=mayan-proof
MAYAN_S3_SECRET_KEY=$(openssl rand -hex 16)
MAYAN_DB_PASSWORD=$(openssl rand -hex 16)
MAYAN_ADMIN_PASSWORD=$(openssl rand -hex 16)
MAYAN_SECRET_KEY=$(openssl rand -hex 32)
MAYAN_EMAIL_HOST=relay.egx.test
MAYAN_EMAIL_FROM_ADDRESS=mayan@egx.test
MAYAN_OIDC_CLIENT_SECRET=$(openssl rand -hex 16)
EOF
sh docker/mayan/fetch-models.sh
# One Mayan on its own serves both hosts. Its first boot takes minutes, so the images build meanwhile.
mayan up -d
mayan_token=pending
write_host_env h1
write_host_env h2
host h1 build
log "waiting for the shared Mayan"
mayan up -d --wait --wait-timeout 600 mayan
mayan run --rm -T mayan-setup < /dev/null
mayan_token=$(mayan run --rm --no-deps -T --entrypoint cat mayan-setup /run/egx/mayan/service-token < /dev/null)
[[ -n $mayan_token ]] || fail "mayan-setup wrote no token"
write_host_env h1
write_host_env h2

log "starting the two hosts and the load balancer"
# The BFF session tickets are protected with a key ring both hosts share, so this is the same
# shape as a deployment: without the shared ring a session cannot move between hosts.
mkdir -p "$work/keyring"
# Keep the directories runner-owned so cleanup can unlink files published by nginx as root.
mkdir -p "$work/assets/runtime.html/assets" "$work/assets/studio.html/assets"
chmod 0777 "$work/keyring"
openssl req -x509 -newkey rsa:2048 -nodes -keyout "$work/key.pem" -out "$work/cert.pem" \
    -days 1 -subj /CN=egx-genesis-proof >/dev/null 2>&1
openssl pkcs12 -export -out "$work/keyring/egx-keyring.pfx" -inkey "$work/key.pem" \
    -in "$work/cert.pem" -passout pass:throwaway >/dev/null 2>&1
# OpenSSL 3 writes the PKCS#12 0600, and the API runs as uid 1654: without this the container
# cannot read its own key ring certificate and dies at start-up on a Linux engine.
chmod 0644 "$work/keyring/egx-keyring.pfx"
docker run --rm -v "$work/keyring:/var/lib/egx/keyring:ro" --entrypoint sh \
    "$project/egx-genesis-api:local" -c 'test -r /var/lib/egx/keyring/egx-keyring.pfx' ||
    fail "the API container cannot read the key ring certificate"

# Both workers use the same PostgreSQL. Attach the throwaway database to the two
# otherwise independent Compose networks without publishing PostgreSQL on the host.
for name in h1 h2; do
    host "$name" create
    docker network connect --alias mayan-proof "${project}-${name}_default" "$project-mayan-mayan-1"
done
postgres_image=$(docker compose config --images postgres)
docker run -d --name "$database" --network "${project}-h1_default" --network-alias postgres \
    -e POSTGRES_USER=egx -e POSTGRES_PASSWORD=throwaway -e POSTGRES_DB=egx_genesis \
    -v "$repo/docker/postgres/bootstrap.sql:/opt/egx/bootstrap.sql:ro" \
    -v "$repo/docker/postgres/initdb-bootstrap.sh:/docker-entrypoint-initdb.d/10-bootstrap.sh:ro" \
    "$postgres_image" >/dev/null
docker network connect --alias postgres "${project}-h2_default" "$database"
deadline=$((SECONDS + 60))
until docker exec "$database" pg_isready -h 127.0.0.1 -U egx -d egx_genesis >/dev/null 2>&1; do
    (( SECONDS < deadline )) || fail "PostgreSQL did not initialize"
    sleep 1
done
host h1 run --rm --no-deps worker migrate
host h1 run --rm --no-deps \
    -e 'Workflows__ConnectionString=Host=postgres;Port=5432;Username=egx;Password=throwaway;Database=egx_genesis' \
    worker migrate-workflows

for name in h1 h2; do
    # `up --wait` reports a finished one-shot job as a failure, so those run on their own.
    # shellcheck disable=SC2046 # service names, one word each
    host "$name" up -d --wait --wait-timeout 600 \
        $(host "$name" config --services | grep -vx seaweedfs-init)
    host "$name" run --rm -T seaweedfs-init
    # The settings this host's API really got reach the shared Mayan and are accepted by it.
    host "$name" exec -T api bash -c 'exec 3<>/dev/tcp/mayan-proof/8000
        printf "GET /api/v4/document_types/ HTTP/1.1\r\nHost: mayan-proof\r\nAuthorization: Token %s\r\nConnection: close\r\n\r\n" "$Mayan__Token" >&3
        head -n 1 <&3' | grep -q " 200 " || fail "$name cannot use the shared Mayan"
done
lb up -d
wait_for_status UP 90

log "both hosts serve traffic"
# The hosts must run the same services from the same images. The set itself is not fixed
# here: adding a service to deploy/compose.yml must not require editing this count.
images_h1=$(host h1 ps --format '{{.Service}} {{.Image}}' | sort)
images_h2=$(host h2 ps --format '{{.Service}} {{.Image}}' | sort)
[[ -n "$images_h1" ]] || fail "no services are running on h1"
[[ "$images_h1" == "$images_h2" ]] || fail "the hosts are not identical: $(diff <(echo "$images_h1") <(echo "$images_h2"))"
assert_served_by_both_hosts /healthz
assert_served_by_both_hosts /runtime/
assert_served_by_both_hosts /studio/
# Only private peer addresses can reach host refresh; the public gateway keeps it internal.
refresh_status=$(curl -sS --max-time 5 -o /dev/null -w '%{http_code}' -X POST \
    "http://127.0.0.1:$lb_port/internal/releases/refresh")
[[ $refresh_status == 404 ]] || fail "the load balancer exposed internal Release refresh: $refresh_status"
response=$(curl -sS --max-time 5 -X POST -H 'Host: egx.test' -H 'Origin: https://egx.test' \
    -H 'X-Forwarded-Proto: https' "http://127.0.0.1:$lb_port/api/runtime/probe")
grep -q '"origin_mismatch"' <<< "$response" || fail "client-supplied forwarding reached the API: $response"
runtime_asset() {
    curl -fsS --max-time 5 "http://127.0.0.1:$lb_port/runtime/" |
        sed -n 's/.*<link rel="stylesheet"[^>]*href="\(\/runtime\/assets\/[^"]*\)".*/\1/p' | head -n 1
}
old_asset=$(runtime_asset)
[[ -n $old_asset ]] || fail "the Runtime entry does not reference its stylesheet"
assert_served_by_both_hosts "$old_asset"
printf '%s\n' "$images_h1"

log "killing h2 is routed around"
load_start "$work/kill.log"
host h2 kill
wait_for_status DOWN 15 api/h2
wait_for_status DOWN 15 runtime/h2
wait_for_status DOWN 15 studio/h2
load_stop

# A request already in flight to h2 when it dies cannot be rescued, and it is not retried: its
# outcome is uncertain and a write must not be replayed (ADR-0040). Everything else must have
# been answered by h1.
lost=$(grep -cv '^200 ' "$work/kill.log" || true)
# The bound scales with the traffic: only requests already in flight to h1 can be lost.
allowed=$(( $(wc -l < "$work/kill.log") / 10 + 5 ))
(( lost <= allowed )) || fail "killing h2 lost $lost requests (at most $allowed): $(grep -v '^200 ' "$work/kill.log" | head -3)"
if grep -v '^200 ' "$work/kill.log" | grep -q ' h[12]$'; then
    fail "a failed request was answered by a host: $(grep -v '^200 ' "$work/kill.log" | head -3)"
fi

load_start "$work/after.log"
until [[ $(wc -l < "$work/after.log") -ge 40 ]]; do sleep 0.2; done
load_stop
assert_no_failures "$work/after.log" "serving with h2 down"
if grep -qv ' h1$' "$work/after.log"; then
    fail "h1 should be the only host answering while h2 is down: $(grep -v ' h1$' "$work/after.log" | head -3)"
fi
printf 'h2 is DOWN: %s request(s) in flight were lost, %s served by h1 without a failure\n' \
    "$lost" "$(wc -l < "$work/after.log")"

log "refusing a Mayan per host"
cp "$work/h1.env" "$work/h1.env.keep"
{ grep -v '^MAYAN_' "$work/h1.env.keep"; grep '^MAYAN_[A-Z_]*=' "$work/mayan.env"; echo MAYAN_MODE=included; } > "$work/h1.env"
if refused=$(deploy_local deploy/deploy-host.sh h1 "host.docker.internal:$(api_port h1)" 2>&1); then
    fail "the rollout accepted a Mayan on every host"
fi
grep -q 'MAYAN_MODE=included is for one Genesis server' <<< "$refused" || fail "unexpected refusal: $refused"
mv "$work/h1.env.keep" "$work/h1.env"

log "refusing to drain the only live host and recovering the other"
if deploy_local deploy/deploy-host.sh h1 "host.docker.internal:$(api_port h1)"; then
    fail "the rollout accepted a drain with no healthy peer"
fi
wait_for_status UP 5 api/h1
keyring_dir="$work/missing-keyring" write_host_env h2
load_start "$work/recovery.log"
if deploy; then
    fail "the rollout accepted h2 without a key ring"
fi
for backend in api runtime studio; do
    wait_for_status MAINT 5 "$backend/h2"
done
write_host_env h2
deploy
load_stop
assert_no_failures "$work/recovery.log" "the failed deployment and subsequent recovery"
wait_for_status UP 60
assert_served_by_both_hosts /healthz

log "deploying host by host"
host_containers() {
    for name in h1 h2; do host "$name" ps -q; done | sort
}
# A deploy has to replace containers to prove anything, so both hosts move to a new image tag.
# The second deploy keeps that tag, which is what makes it a no-op.
for image in api worker studio; do
    docker tag "$project/egx-genesis-$image:local" "$project/egx-genesis-$image:proof2"
done
mkdir -p "$work/release"
printf 'body { color: #234; }\n' > "$work/release/release2.css"
new_asset=/runtime/assets/release2.css
docker build -t "$project/egx-genesis-runtime:proof2" -f - "$work/release" <<EOF
FROM $project/egx-genesis-runtime:local
RUN rm -rf /usr/share/nginx/html/assets && mkdir /usr/share/nginx/html/assets \
    && sed -i 's|$old_asset|$new_asset|' /usr/share/nginx/html/runtime.html
COPY release2.css /usr/share/nginx/html/assets/
EOF
write_host_env h1 proof2
write_host_env h2 proof2
before=$(host_containers)
load_start "$work/deploy.log"
sample_start "$work/deploy.status"
deploy_local deploy/deploy-host.sh h1 "host.docker.internal:$(api_port h1)"
assert_served_by_both_hosts "$old_asset"
assert_served_by_both_hosts "$new_asset"
deploy_local deploy/deploy-host.sh h2 "host.docker.internal:$(api_port h2)"
load_stop
sample_stop
assert_no_failures "$work/deploy.log" "the deploy"
for name in h1 h2; do
    for backend in api runtime studio; do
        grep -q "^$backend/$name MAINT" "$work/deploy.status" || fail "$name was never drained from the $backend backend"
    done
done
wait_for_status UP 30
[[ $before != "$(host_containers)" ]] || fail "the deploy replaced no container, so it proved nothing"
assert_served_by_both_hosts "$old_asset"
assert_served_by_both_hosts "$new_asset"
printf '%s requests were served while both hosts were replaced one at a time\n' "$(wc -l < "$work/deploy.log")"

log "deploying again changes nothing"
before=$(host_containers)
load_start "$work/redeploy.log"
deploy
load_stop
assert_no_failures "$work/redeploy.log" "the second deploy"
after=$(host_containers)
[[ $before == "$after" ]] || fail "the second deploy replaced containers: $before -> $after"

log "two-host proof passed: failover, host-by-host deploy and idempotency"
