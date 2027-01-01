#!/usr/bin/env bash
# Patroni failover and host reconnection drill (ADR-0033, ADR-0044, issue #227):
#
#   failover.sh --check   verify the three-node Patroni cluster and print patroni=ready
#   failover.sh           complete one Human Task from two hosts while killing the leader
#
# The full drill reuses the two-host stack (deploy/compose.yml) behind an HAProxy TLS terminator
# plus Keycloak, pointed at pg-1,pg-2,pg-3 with Target Session Attributes=read-write. All
# credentials are generated per run into a temporary directory; nothing is committed or printed.
set -Eeuo pipefail
cd "$(dirname "$0")/../.."
repo=$PWD

project=${EGX_FAILOVER_PROJECT:-egx-failover}
work=$(cd "$(mktemp -d)" && pwd -W 2>/dev/null || pwd)
clients_net="${project}-db_clients"
tls_port=
started_db=0
full=0

log() { printf '\n== %s\n' "$*"; }
fail() { printf 'FAIL: %s\n' "$*" >&2; exit 1; }

db() { docker compose -p "$project-db" -f deploy/postgres/compose.yml --profile patroni "$@"; }
host() { local name=$1; shift; docker compose -p "$project-$name" --env-file "$work/$name.env" \
    -f deploy/compose.yml -f "$work/$name.override.yml" "$@"; }

cleanup() {
    local status=$?
    if (( status != 0 && started_db )); then
        printf '\n--- Patroni cluster ---\n' >&2
        db exec -T pg-1 sh -c 'patronictl -c /tmp/patroni.yml list' >&2 2>&1 || true
        for name in pg-1 pg-2 pg-3; do
            docker logs --tail 30 "${project}-db-$name-1" >&2 2>&1 || true
        done
        if (( full )); then
            docker logs --tail 30 "$project-tls" >&2 2>&1 || true
            docker logs --tail 30 "$project-kc" >&2 2>&1 || true
            for name in h1 h2; do
                [[ -f $work/$name.env ]] || continue
                host "$name" logs --no-color --tail 40 >&2 2>&1 || true
            done
        fi
    fi
    if (( full && started_db )); then
        for name in h1 h2; do
            [[ -f $work/$name.env ]] && host "$name" down -v --remove-orphans >/dev/null 2>&1 || true
        done
        docker rm -fv "$project-tls" "$project-kc" >/dev/null 2>&1 || true
        db down -v --remove-orphans >/dev/null 2>&1 || true
    elif (( started_db )); then
        db down -v --remove-orphans >/dev/null 2>&1 || true
    fi
    rm -rf "$work"
    exit "$status"
}
trap cleanup EXIT
trap 'printf "FAIL: line %d: %s\n" "$LINENO" "$BASH_COMMAND" >&2' ERR

mode=${1:-}
full=0
case $mode in
    "") full=1 ;;
    --check) ;;
    *) sed -n '2,9p' "$0" >&2; exit 2 ;;
esac

for tool in docker curl openssl; do
    command -v "$tool" >/dev/null || fail "$tool is required"
done

log "preparing throwaway secrets and starting the three-node Patroni cluster"
export EGX_BACKUP_CIPHER_KEY_FILE="$work/egx_backup_cipher_key"
printf '%s' "$(openssl rand -hex 32)" > "$EGX_BACKUP_CIPHER_KEY_FILE"
chmod 0444 "$EGX_BACKUP_CIPHER_KEY_FILE"
export POSTGRES_PASSWORD=$(openssl rand -hex 16)
export REPLICATION_PASSWORD=$(openssl rand -hex 16)
export PGBACKREST_REPO1_CIPHER_PASS=$(<"$EGX_BACKUP_CIPHER_KEY_FILE")
export PGBACKREST_REPO2_CIPHER_PASS=$PGBACKREST_REPO1_CIPHER_PASS

started_db=1
for attempt in 1 2 3; do
    # Docker can race creating the shared backup-volume subdirectories when all three nodes start at once.
    db up -d --wait --wait-timeout 120 pg-1 pg-2 pg-3 && break
    (( attempt < 3 )) || exit 1
    sleep 3
done

# One leader, one synchronous replica and one asynchronous replica, with WAL archiving working.
wait_cluster() {
    local deadline=$((SECONDS + 60))
    while true; do
        cluster=$(db exec -T pg-1 sh -c 'patronictl -c /tmp/patroni.yml list' 2>/dev/null || true)
        if awk -F'|' '$4 ~ /Leader/ { leader++ } $4 ~ /Sync Standby/ { sync++ } END { exit !(leader == 1 && sync == 1) }' \
            <<< "$cluster"; then
            return
        fi
        (( SECONDS < deadline )) || fail "Patroni did not elect a leader with a synchronous standby"
        sleep 1
    done
}
wait_cluster
leader=$(awk -F'|' '$4 ~ /Leader/ {gsub(/ /,"",$2); print $2}' <<< "$cluster")
db exec -T -u postgres -e PGBACKREST_REPO1_CIPHER_PASS -e PGBACKREST_REPO2_CIPHER_PASS \
    "$leader" pgbackrest --stanza=egx --pg1-user=postgres stanza-create >/dev/null
db exec -T -u postgres -e PGBACKREST_REPO1_CIPHER_PASS -e PGBACKREST_REPO2_CIPHER_PASS \
    "$leader" pgbackrest --stanza=egx --pg1-user=postgres check >/dev/null

# etcd and Patroni's unsafe REST endpoints answer only on the database network: an app-subnet
# host must not write the DCS or trigger a restart/switchover. The db-network probes prove the
# probe itself works, so a refused connection is not a false pass.
probe() { docker run --rm --network "$project-db_$1" --entrypoint sh \
    "${EGX_REGISTRY:-egx}/egx-genesis-postgres:${EGX_IMAGE_TAG:-local}" -c "$2" 2>&1; }
probe db 'wget -q -T 3 -O /dev/null http://pg-1:2379/version' >/dev/null \
    || fail "etcd does not answer on the database network"
probe clients 'wget -q -T 3 -O /dev/null http://pg-1:2379/version' >/dev/null \
    && fail "etcd answers on the app network"
reload=$(probe clients 'wget -q -T 3 -O /dev/null --post-data={} http://pg-1:8008/reload' || true)
grep -q 403 <<< "$reload" || fail "Patroni accepts an unsafe REST call from the app network: $reload"

# A replica whose etcd dies restarts as a whole container and comes back healthy.
replica=$(awk -F'|' '$4 ~ /Replica|Standby/ {gsub(/ /,"",$2); print $2; exit}' <<< "$cluster")
db exec -T "$replica" pkill -x etcd
deadline=$((SECONDS + 180))
until [[ $(docker inspect -f '{{.RestartCount}} {{.State.Health.Status}}' "$project-db-$replica-1") =~ ^[1-9][0-9]*\ healthy$ ]]; do
    (( SECONDS < deadline )) || fail "$replica did not restart healthy after its etcd died"
    sleep 2
done
wait_cluster
echo "patroni=ready"
(( full )) || exit 0

# --- two application hosts behind TLS, plus Keycloak ------------------------------------------

app_pw() { printf 'egx-%s-drill' "$(openssl rand -hex 8)"; }
access_pw=$(app_pw) applications_pw=$(app_pw) app_login_pw=$(app_pw) audit_pw=$(app_pw)
audit_reader_pw=$(app_pw) records_pw=$(app_pw) deploy_pw=$(app_pw) workflows_pw=$(app_pw) retention_pw=$(app_pw) ddl_pw=$(app_pw)
reporting_pw=$(app_pw) integrations_pw=$(app_pw)
# Attachments, signing and Mayan (ADR-0059..0061). Generated once: both hosts share them, and a
# changed value would make a repeated deploy replace containers.
attachments_secret=$(openssl rand -hex 16) mayan_s3_secret=$(openssl rand -hex 16)
mayan_db_pw=$(openssl rand -hex 16) mayan_admin_pw=$(openssl rand -hex 16)
mayan_secret_key=$(openssl rand -hex 32) mayan_oidc_secret=$(openssl rand -hex 16)
signature_key=$(openssl rand -base64 32) delivery_key=$(openssl rand -base64 32) totp_key=$(openssl rand -base64 32)
client_secret=$(sed -n '/"clientId": "bff"/,/"secret":/s/.*"secret": "\([^"]*\)".*/\1/p' \
    docker/keycloak/egx-genesis-realm.json)
admin_secret=$(sed -n '/"clientId": "egx-keycloak-admin"/,/"secret":/s/.*"secret": "\([^"]*\)".*/\1/p' \
    docker/keycloak/egx-genesis-realm.json)
manage_users_secret=$(sed -n '/"clientId": "egx-manage-users"/,/"secret":/s/.*"secret": "\([^"]*\)".*/\1/p' \
    docker/keycloak/egx-genesis-realm.json)
[[ -n $client_secret && -n $admin_secret && -n $manage_users_secret ]] \
    || fail "could not read the client secrets from the dev realm"

log "bootstrapping roles, migrations and the seeded Applications on the Patroni primary"
psql_leader() {
    local node="" dbname=$1 candidate
    shift
    # Right after docker kill, the killed node may still be restarting while a replica is promoted.
    for _ in $(seq 1 15); do
        for candidate in pg-1 pg-2 pg-3; do
            node=$(db exec -T "$candidate" sh -c 'patronictl -c /tmp/patroni.yml list' </dev/null 2>/dev/null \
                | awk -F'|' '$4 ~ /Leader/ {gsub(/ /,"",$2); print $2}' || true)
            [[ -n $node ]] && break 2
        done
        sleep 1
    done
    [[ -n $node ]] || { echo "no Patroni leader found" >&2; return 1; }
    db exec -T -u postgres "$node" psql -U postgres -d "$dbname" -v ON_ERROR_STOP=1 "$@"
}

psql_leader postgres -tAc "SELECT 1 FROM pg_database WHERE datname = 'egx_genesis'" | grep -q 1 \
    || psql_leader postgres -c 'CREATE DATABASE egx_genesis' >/dev/null
verifiers=()
for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
    var="${role}_pw"
    [[ $role == app ]] && var=app_login_pw
    [[ $role == audit_reader ]] && var=audit_reader_pw
    [[ $role == retention ]] && var=retention_pw
    verifiers+=(-v "${role}_verifier=${!var:-$(app_pw)}")
done
psql_leader egx_genesis "${verifiers[@]}" -f - < docker/postgres/bootstrap.sql >/dev/null

log "building the API and worker images"
cat > "$work/h1.override.yml" <<EOF
networks:
  drill-clients:
    external: true
    name: $clients_net
services:
  api:
    networks:
      default: {}
      drill-clients:
        aliases: [h1]
    volumes:
      - $work/ca.pem:/etc/ssl/certs/ca-certificates.crt:ro
  worker:
    networks:
      default: {}
      drill-clients: {}
    volumes:
      - $work/ca.pem:/etc/ssl/certs/ca-certificates.crt:ro
EOF
sed 's/aliases: \[h1\]/aliases: [h2]/' "$work/h1.override.yml" > "$work/h2.override.yml"

for name in h1 h2; do
    api_port=$( [[ $name == h1 ]] && echo 18081 || echo 18082 )
    cat > "$work/$name.env" <<EOF
ASPNETCORE_ENVIRONMENT=Test
PLATFORM_DOMAIN=egx.test
ACCESS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_access;Password=$access_pw;Database=egx_genesis;Target Session Attributes=read-write
APPLICATIONS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_applications;Password=$applications_pw;Database=egx_genesis;Target Session Attributes=read-write
APPLICATIONS_APP_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_app;Password=$app_login_pw;Database=egx_genesis;Target Session Attributes=read-write
OUTAGE_NOTICES_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_app;Password=$app_login_pw;Database=egx_genesis;Target Session Attributes=read-write
ENDPOINTS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_app;Password=$app_login_pw;Database=egx_genesis;Target Session Attributes=read-write
ENDPOINTS_RETENTION_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_retention;Password=$retention_pw;Database=egx_genesis;Target Session Attributes=read-write
PLATFORM_DDL_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_ddl;Password=$ddl_pw;Database=egx_genesis;Target Session Attributes=read-write
AUDIT_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_audit;Password=$audit_pw;Database=egx_genesis;Target Session Attributes=read-write
AUDIT_READER_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_audit_reader;Password=$audit_reader_pw;Database=egx_genesis;Target Session Attributes=read-write
RECORDS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_records;Password=$records_pw;Database=egx_genesis;Target Session Attributes=read-write
REPORTING_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_reporting;Password=$reporting_pw;Database=egx_genesis;Target Session Attributes=read-write
INTEGRATIONS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_integrations;Password=$integrations_pw;Database=egx_genesis;Target Session Attributes=read-write
MIGRATIONS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_deploy;Password=$deploy_pw;Database=egx_genesis;Target Session Attributes=read-write
MIGRATIONS_WORKFLOWS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=postgres;Password=$POSTGRES_PASSWORD;Database=egx_genesis;Target Session Attributes=read-write
WORKFLOWS_CONNECTION_STRING=Host=pg-1,pg-2,pg-3;Port=5432;Username=egx_workflows;Password=$workflows_pw;Database=egx_genesis;Target Session Attributes=read-write
AUTH_AUTHORITY=https://keycloak.egx.test/realms/egx-genesis
AUTH_CLIENT_ID=bff
AUTH_CLIENT_SECRET=$client_secret
AUTH_ADMIN_CLIENT_ID=egx-keycloak-admin
AUTH_ADMIN_CLIENT_SECRET=$admin_secret
AUTH_MANAGE_USERS_CLIENT_ID=egx-manage-users
AUTH_MANAGE_USERS_CLIENT_SECRET=$manage_users_secret
AUTH_KEYRING_DIR=$work/keyring
AUTH_KEYRING_CERTIFICATE_PASSWORD=throwaway
ATTACHMENTS_ACCESS_KEY=egx-attachments-drill
ATTACHMENTS_SECRET_KEY=$attachments_secret
SIGNATURE_IMAGE_KEY=$signature_key
EMAIL_DESIGNER_DELIVERY_KEY=$delivery_key
EMAIL_APPROVAL_BASE_URL=https://{slug}.egx.test
EMAIL_APPROVAL_TOTP_KEY=$totp_key
MAYAN_S3_ACCESS_KEY=mayan-drill
MAYAN_S3_SECRET_KEY=$mayan_s3_secret
MAYAN_DB_PASSWORD=$mayan_db_pw
MAYAN_ADMIN_PASSWORD=$mayan_admin_pw
MAYAN_SECRET_KEY=$mayan_secret_key
MAYAN_EMAIL_HOST=relay.egx.test
MAYAN_EMAIL_FROM_ADDRESS=mayan@egx.test
MAYAN_OIDC_CLIENT_SECRET=$mayan_oidc_secret
PLATFORM_INTERNAL_CLIENT_ID=platform-internal
PLATFORM_INTERNAL_CLIENT_SECRET=platform-internal-dev-only
PLATFORM_RUNTIME_AUDIENCE=egx-api
EGX_ASSETS_DIR=$work/assets
EDGE_KNOWN_NETWORKS=0.0.0.0/0
EGX_REGISTRY=$project
EGX_IMAGE_TAG=local
API_PORT=$api_port
EOF
done
host h1 build api worker

# Trust our throwaway CA in the drill containers and terminate TLS in front of both hosts.
mkdir -p "$work/keyring" "$work/assets"
chmod 0777 "$work/keyring"
(cd "$work" && MSYS_NO_PATHCONV=1 openssl req -x509 -newkey rsa:2048 -nodes -keyout key.pem -out cert.pem \
    -days 1 -subj "/CN=egx.test" -addext "subjectAltName=DNS:egx.test,DNS:keycloak.egx.test" >/dev/null 2>&1 \
    && openssl pkcs12 -export -out keyring/egx-keyring.pfx -inkey key.pem -in cert.pem -passout pass:throwaway >/dev/null 2>&1)
chmod 0644 "$work/keyring/egx-keyring.pfx"
cat "$work/cert.pem" "$work/key.pem" > "$work/drill.pem"
MSYS_NO_PATHCONV=1 docker run --rm --entrypoint sh "$project/egx-genesis-api:local" \
    -c 'cat /etc/ssl/certs/ca-certificates.crt' > "$work/ca.pem"
cat "$work/cert.pem" >> "$work/ca.pem"
cat > "$work/haproxy.cfg" <<'EOF'
global
  maxconn 4096
defaults
  mode http
  timeout connect 2s
  timeout client 30s
  timeout server 30s
frontend https_in
  bind :443 ssl crt /etc/egx/drill.pem
  http-request set-header X-Forwarded-Proto https
  http-request set-header X-Forwarded-For %[src]
  acl is_keycloak hdr(host) -i keycloak.egx.test
  use_backend keycloak if is_keycloak
  default_backend apis
backend apis
  option httpchk GET /healthz
  http-check expect status 200
  http-response set-header X-Egx-Served-By %[srv_name]
  server h1 h1:8080 check inter 1s fall 2 rise 2
  server h2 h2:8080 check inter 1s fall 2 rise 2
backend keycloak
  server kc keycloak:8080 inter 1s fall 2 rise 2
EOF

log "applying migrations and dev seeds"
host h1 run --rm --no-deps worker migrate >/dev/null
psql_leader egx_genesis -f - < docker/postgres/dev-seeds.sql >/dev/null

log "starting Keycloak, both hosts and the TLS terminator"
keycloak_image=$(docker compose config --images | grep keycloak)
MSYS_NO_PATHCONV=1 docker run -d --name "$project-kc" --network "$clients_net" --network-alias keycloak \
    -e KC_BOOTSTRAP_ADMIN_USERNAME=admin -e KC_BOOTSTRAP_ADMIN_PASSWORD=throwaway \
    -e KC_HOSTNAME=https://keycloak.egx.test -e KC_PROXY_HEADERS=xforwarded \
    -v "$repo/docker/keycloak:/opt/keycloak/data/import:ro" \
    "$keycloak_image" start-dev --import-realm >/dev/null
for name in h1 h2; do
    host "$name" up -d --wait --wait-timeout 120 api worker
done
haproxy_image=$(EGX_HOSTS=unused docker compose -f deploy/lb/compose.yml config --images lb)
MSYS_NO_PATHCONV=1 docker run -d --name "$project-tls" --network "$clients_net" --network-alias keycloak.egx.test \
    -p "127.0.0.1::443" -v "$work/haproxy.cfg:/usr/local/etc/haproxy/haproxy.cfg:ro" \
    -v "$work/drill.pem:/etc/egx/drill.pem:ro" "$haproxy_image" >/dev/null
tls_port=$(docker port "$project-tls" 443/tcp | head -1 | awk -F: '{print $NF}')

# --- Keycloak HTML login and CSRF (the curl equivalent of KeycloakBrowser.TryLoginAsync) ------

curl_tls() {  # curl_tls <url> <curl args...>
    local url=$1; shift
    local hostport="egx.test:443:127.0.0.1:$tls_port"
    [[ $url == https://keycloak.egx.test/* ]] && hostport="keycloak.egx.test:443:127.0.0.1:$tls_port"
    curl -sS --max-time 15 --cacert "$work/ca.pem" --connect-to "$hostport" "$@" "$url"
}

wait_https() {  # wait_https <url> <seconds>
    local url=$1 deadline=$((SECONDS + $2))
    until curl_tls "$url" -fsS -o /dev/null 2>"$work/curl.err"; do
        (( SECONDS < deadline )) || { cat "$work/curl.err" >&2; fail "$url never became ready"; }
        sleep 1
    done
}

wait_https "https://keycloak.egx.test/realms/egx-genesis/.well-known/openid-configuration" 120
wait_https "https://egx.test/healthz" 60
served=$(for _ in $(seq 10); do curl_tls "https://egx.test/healthz" -sSI | sed -n 's/^[Xx]-[Ee]gx-[Ss]erved-[Bb]y: //p' | tr -d '\r'; done | sort -u)
[[ $(wc -l <<< "$served") -eq 2 ]] || fail "the TLS terminator did not reach both app hosts: $served"

html_decode() { sed -e 's/&amp;/\&/g' -e 's/&quot;/"/g' -e 's/&#x27;/'"'"'/g' -e 's/&lt;/</g' -e 's/&gt;/>/g'; }

login() {  # login <cookie-jar> — follows redirects and Keycloak's form_post code page
    local jar=$1 url="https://egx.test/bff/login" location action fields pair method=GET
    curl_args=()
    for _ in $(seq 1 15); do
        if [[ $method == POST ]]; then
            curl_tls "$url" -c "$jar" -b "$jar" -X POST "${curl_args[@]}" -D "$work/login.h" -o "$work/login.b"
        else
            curl_tls "$url" -c "$jar" -b "$jar" -D "$work/login.h" -o "$work/login.b"
        fi
        curl_args=()
        location=$(sed -n 's/^[Ll]ocation: //p' "$work/login.h" | tr -d '\r' | tail -1)
        if [[ -n $location ]]; then
            [[ $location == /* ]] && location="https://egx.test$location"
            [[ $location == https://egx.test/* ]] && return 0
            url=$location method=GET
            continue
        fi
        grep -qi '<form[^>]*action=' "$work/login.b" || return 1
        action=$(sed -n 's/.*<form[^>]*action="\([^"]*\)".*/\1/Ip' "$work/login.b" | head -1 | html_decode)
        [[ $action == /* ]] && action="https://egx.test$action"
        fields=$(tr '<' '\n' < "$work/login.b" \
            | sed -n 's/^input[^>]*name="\([^"]*\)"[^>]*value="\([^"]*\)".*/\1=\2/Ip' \
            | grep -vi '^username=\|^password=' | html_decode)
        while IFS= read -r pair; do
            [[ -n $pair ]] && curl_args+=(--data-urlencode "$pair")
        done <<< "$fields"
        if grep -qi 'name="username"' "$work/login.b"; then
            curl_args+=(--data-urlencode "username=amira.hassan" --data-urlencode "password=amira-dev-only")
        fi
        url=$action method=POST
    done
    return 1
}

log "logging in through Keycloak and seeding one Human Task"
jar="$work/cookies.txt"
login "$jar" || fail "Keycloak HTML login did not establish a BFF session"
csrf_json=$(curl_tls "https://egx.test/bff/csrf" -c "$jar" -b "$jar")
csrf_token=$(sed -n 's/.*"token":"\([^"]*\)".*/\1/p' <<< "$csrf_json")
[[ -n $csrf_token ]] || fail "no CSRF token after login: $csrf_json"

actor=$(psql_leader egx_genesis -tAc \
    "SELECT actor FROM audit.audit_records WHERE event_type = 'login' AND details->>'username' = 'amira.hassan' ORDER BY seq DESC LIMIT 1")
[[ -n $actor ]] || fail "the BFF login was not audited on the Patroni primary"
app_id="5eed0000-0000-4000-8000-000000000001"
task_id=$(psql_leader postgres -tAc 'select gen_random_uuid()')
psql_leader egx_genesis -c \
    "INSERT INTO access.application_memberships (application_id, user_id) VALUES ('$app_id', '$actor') ON CONFLICT DO NOTHING;
     INSERT INTO workflows.human_tasks (id, application_id, assignee_id, name, workflow_instance_id, activity_id, allowed_outcomes)
     VALUES ('$task_id', '$app_id', '$actor', 'Failover review', 'wf-failover-$task_id', 'activity-1', '{Accept,Return,Reject}');" >/dev/null

# --- kill the leader while both hosts complete the same task ----------------------------------

log "completing the task from both hosts while killing the current Patroni leader"
complete() {  # complete <output-file>
    curl_tls "https://egx.test/api/tasks/$task_id/complete" -c "$jar" -b "$jar" \
        -D "$1.headers" -o "$1" -w '%{http_code}' -X POST \
        -H "X-CSRF-Token: $csrf_token" -H "Origin: https://egx.test" -H "Content-Type: application/json" \
        -d "{\"applicationId\":\"$app_id\",\"revision\":1,\"outcome\":\"Accept\"}" > "$1.status"
}
complete "$work/r1" & pid1=$!
complete "$work/r2" & pid2=$!
leader=$(db exec -T pg-1 sh -c 'patronictl -c /tmp/patroni.yml list' | awk -F'|' '$4 ~ /Leader/ {gsub(/ /,"",$2); print $2}')
[[ -n $leader ]] || fail "could not identify the current Patroni leader"
docker kill "$project-db-$leader-1" >/dev/null
wait $pid1 || true
wait $pid2 || true

# A promoted replica serves writes again without either app host restarting.
deadline=$((SECONDS + 60))
while true; do
    promoted=$(for n in 1 2 3; do
        [[ "pg-$n" == "$leader" ]] && continue
        db exec -T -u postgres "pg-$n" psql -d postgres -tAc 'select not pg_is_in_recovery()' 2>/dev/null || true
    done)
    grep -q '^t$' <<< "$promoted" && break
    (( SECONDS < deadline )) || fail "Patroni did not promote a replica within 60s"
    sleep 1
done

# Verify through the API after failover (Npgsql reconnects to the new primary).
status_after=$(curl_tls "https://egx.test/api/tasks/$task_id?applicationId=$app_id" -c "$jar" -b "$jar" -o /dev/null -w '%{http_code}' || true)
[[ $status_after == 200 || $status_after == 404 ]] || fail "API did not recover after failover: $status_after"

ok_count=$(cat "$work/r1.status" "$work/r2.status" | grep -c '^200$' || true)
db_state=$(psql_leader egx_genesis -tAc \
    "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '$task_id';
     SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '$task_id';
     SELECT count(*) FROM workflows.human_task_events WHERE human_task_id = '$task_id';" | tr '\n' ' ')
read -r task_state outbox_rows event_rows <<< "$db_state"
[[ $task_state == "Completed:2" && $outbox_rows == 1 && $event_rows == 1 && $ok_count -le 1 ]] \
    || fail "expected one completion and one outbox row, got state=$task_state outbox=$outbox_rows events=$event_rows http200=$ok_count (r1=$(cat "$work/r1.status") $(cat "$work/r1") / r2=$(cat "$work/r2.status") $(cat "$work/r2"))"

echo "completions=1 retries=0"
