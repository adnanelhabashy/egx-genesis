#!/bin/sh
# Renders the load balancer configuration from EGX_HOSTS, validates it, then runs HAProxy.
# Runs inside the load balancer container, as the image's unprivileged haproxy account.
#
#   EGX_HOSTS                     "name=api-address,runtime-address[,studio-address] ..." (required)
#   EGX_STUDIO_ENABLED            true routes /studio/ as well; dev and test only (ADR-0035)
#   EGX_SOCKET                    admin socket path inside the container
#   EGX_GATEWAY_SOURCES           internet gateway sources trusted for X-Forwarded-* (ADR-0027)
#   EGX_PARTNER_GATEWAY_SOURCES   partner gateway sources (#96): keep X-Egx-Partner-Gateway only
#                                 from these addresses; empty strips the header everywhere
#
# The addresses are where this load balancer reaches each host's published ports, so the file
# carries no hostnames or addresses of its own (ADR-0039).
set -eu
set -f

: "${EGX_HOSTS:?EGX_HOSTS is required, e.g. \"h1=10.0.0.11:8080,10.0.0.11:8081 h2=10.0.0.12:8080,10.0.0.12:8081\"}"
socket=${EGX_SOCKET:-/tmp/egx-haproxy-admin.sock}
studio_enabled=${EGX_STUDIO_ENABLED:-false}
gateway_sources=${EGX_GATEWAY_SOURCES:-}
partner_gateway_sources=$(printf '%s' "${EGX_PARTNER_GATEWAY_SOURCES:-}" | tr ',' ' ')
config=/tmp/haproxy.cfg

api_servers=""
runtime_servers=""
studio_servers=""
studio_frontend=""
studio_backend=""

for entry in $EGX_HOSTS; do
    name=${entry%%=*}
    addresses=${entry#*=}
    case "$name" in
        ""|*[!a-zA-Z0-9_-]*) echo "Invalid server name '$name'" >&2; exit 1 ;;
    esac
    if [ "$name" = "$addresses" ] || [ "${addresses%%,*}" = "$addresses" ]; then
        echo "EGX_HOSTS entry '$entry' is not name=addresses" >&2
        exit 1
    fi
    api=${addresses%%,*}
    rest=${addresses#*,}
    runtime=${rest%%,*}
    studio=""
    case "$rest" in
        *,*) studio=${rest#*,} ;;
    esac
    if [ -z "$api" ] || [ -z "$runtime" ]; then
        echo "EGX_HOSTS entry '$entry' needs an API and a Runtime address" >&2
        exit 1
    fi
    api_servers="$api_servers
    server $name $api check inter 1s fall 2 rise 2"
    runtime_servers="$runtime_servers
    server $name $runtime check inter 1s fall 2 rise 2"
    if [ "$studio_enabled" = true ]; then
        if [ -z "$studio" ]; then
            echo "EGX_STUDIO_ENABLED needs a Studio address for $name" >&2
            exit 1
        fi
        studio_servers="$studio_servers
    server $name $studio check inter 1s fall 2 rise 2"
    fi
done

forwarding='    http-request del-header X-Forwarded-Proto
    http-request set-header X-Forwarded-For %[src]'
trusted_sources=${gateway_sources:+$gateway_sources }
trusted_sources="$trusted_sources$partner_gateway_sources"
if [ -n "$trusted_sources" ]; then
    forwarding="    acl trusted_gateway src $trusted_sources
    http-request del-header X-Forwarded-Proto unless trusted_gateway
    http-request set-header X-Forwarded-For %[src] unless trusted_gateway"
fi

# ADR-0019 / #96: only the partner gateway segment may mark its calls; every other source's
# header is discarded, so an internal caller cannot claim to be a Partner system.
partner_forwarding='    http-request del-header X-Egx-Partner-Gateway'
if [ -n "$partner_gateway_sources" ]; then
    partner_forwarding="    acl trusted_partner_gateway src $partner_gateway_sources
    http-request del-header X-Egx-Partner-Gateway unless trusted_partner_gateway"
fi

if [ "$studio_enabled" = true ]; then
    studio_frontend="    acl is_studio path /studio
    acl is_studio path_beg /studio/
    use_backend studio if is_studio"
    studio_backend="
backend studio
    balance roundrobin
    default-server init-state fully-down
    http-request replace-path ^/studio/?(.*) /\1
$studio_servers"
fi

cat > "$config" <<EOF
global
    log stdout format raw local0 info
    stats socket $socket mode 600 level admin

defaults
    mode http
    log global
    option httplog
    timeout connect 2s
    timeout client 60s
    timeout server 60s
    timeout http-request 30s
    # Active health checks: a host that stops answering /healthz twice in a row is out of
    # rotation within about two seconds, and comes back after two good checks (ADR-0044).
    option httpchk GET /healthz
    http-check send hdr Host localhost
    # Retry only when the connection never opened, so nothing was sent and no write can be
    # replayed; that covers the moment before the checks notice a dead host.
    retries 2
    option redispatch
    retry-on conn-failure

frontend egx
    bind *:8080
    acl is_internal path,url_dec -m reg -i ^/internal(/|\$)
    http-request deny deny_status 404 if is_internal
    # T23: /sign/{token}, /sign/enroll/{code} and /api/sign/{token}/... carry credentials in
    # the path; suppress those transactions so the LB access/error logs never record them.
    acl is_secret_sign path_beg /sign/
    acl is_secret_sign_api path_beg /api/sign/
    http-request set-log-level silent if is_secret_sign or is_secret_sign_api
$forwarding
$partner_forwarding
    # Which host answered, for operators and for the two-host proof.
    http-response set-header X-Egx-Served-By %s
    acl is_runtime path /runtime
    acl is_runtime path_beg /runtime/
    # T9 Email Approval: the confirm/sign shell and its assets live in the Runtime bundle.
    acl is_sign path /sign
    acl is_sign path_beg /sign/
    use_backend runtime if is_runtime
    use_backend runtime if is_sign
$studio_frontend
    default_backend api

backend api
    balance roundrobin
    default-server init-state fully-down
$api_servers

backend runtime
    balance roundrobin
    default-server init-state fully-down
    http-request replace-path ^/runtime/?(.*) /\1
$runtime_servers
$studio_backend
EOF

haproxy -c -f "$config"
exec haproxy -db -f "$config"
