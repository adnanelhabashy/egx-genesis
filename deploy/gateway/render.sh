#!/bin/sh
# Renders the External Application gateway (ADR-0027, issue #76) and runs before nginx starts.
# The image runs this from /docker-entrypoint.d after its own template pass, so the default
# server it rendered is removed and only the allowlist below is served.
#
#   EGX_EXTERNAL_HOSTS    public host names of the External Applications (required)
#   EGX_GATEWAY_UPSTREAM  host:port of the internal load balancer (required)
#   EGX_KEYCLOAK_URL      public URL of the realm, e.g. https://kc.egx.test (required)
#   EGX_KEYCLOAK_UPSTREAM host:port of Keycloak (required)
#   EGX_TLS_CERT, EGX_TLS_KEY
#                         certificate and key, inside the container (default /etc/egx/tls/)
#
# No hostname or address of its own lives in this file (ADR-0039).
set -eu

: "${EGX_EXTERNAL_HOSTS:?EGX_EXTERNAL_HOSTS is required, e.g. hr.egx.test,procurement.egx.test}"
: "${EGX_GATEWAY_UPSTREAM:?EGX_GATEWAY_UPSTREAM is required, e.g. 10.0.0.10:8080}"
: "${EGX_KEYCLOAK_URL:?EGX_KEYCLOAK_URL is required, e.g. https://kc.egx.test}"
: "${EGX_KEYCLOAK_UPSTREAM:?EGX_KEYCLOAK_UPSTREAM is required, e.g. keycloak:8080}"
cert=${EGX_TLS_CERT:-/etc/egx/tls/tls.crt}
key=${EGX_TLS_KEY:-/etc/egx/tls/tls.key}

for file in "$cert" "$key"; do
    [ -r "$file" ] || { echo "gateway: cannot read $file" >&2; exit 1; }
done

# One bad character in a value would break the configuration or the sed substitution below.
require() {
    case "$2" in
        ""|*[!a-zA-Z0-9._:/-]*) echo "gateway: invalid $1 '$2'" >&2; exit 1 ;;
    esac
}

hosts=""
for host in $(printf '%s' "$EGX_EXTERNAL_HOSTS" | tr ',' ' '); do
    case "$host" in
        ""|*[!a-zA-Z0-9.-]*) echo "gateway: invalid host '$host'" >&2; exit 1 ;;
    esac
    hosts="$hosts $host"
done

case "$EGX_KEYCLOAK_URL" in
    *://*) authority=${EGX_KEYCLOAK_URL#*://} ;;
    *) authority=$EGX_KEYCLOAK_URL ;;
esac
authority=${authority%%/*}
keycloak_host=${authority%%:*}
require EGX_KEYCLOAK_URL "$EGX_KEYCLOAK_URL"
require EGX_KEYCLOAK_UPSTREAM "$EGX_KEYCLOAK_UPSTREAM"
require EGX_GATEWAY_UPSTREAM "$EGX_GATEWAY_UPSTREAM"
require EGX_TLS_CERT "$cert"
require EGX_TLS_KEY "$key"
[ -n "$hosts" ] || { echo "gateway: EGX_EXTERNAL_HOSTS names no host" >&2; exit 1; }

mkdir -p /etc/egx/gateway
cat > /etc/egx/gateway/tls.conf <<EOF
ssl_certificate $cert;
ssl_certificate_key $key;
ssl_protocols TLSv1.2 TLSv1.3;
ssl_prefer_server_ciphers off;
ssl_session_cache shared:egx-gateway:10m;
ssl_session_timeout 10m;
EOF

sed \
    -e "s|@EXTERNAL_HOSTS@|$hosts|g" \
    -e "s|@UPSTREAM@|$EGX_GATEWAY_UPSTREAM|g" \
    -e "s|@KEYCLOAK_HOST@|$keycloak_host|g" \
    -e "s|@KEYCLOAK_UPSTREAM@|$EGX_KEYCLOAK_UPSTREAM|g" \
    /opt/egx/nginx.conf.template > /etc/nginx/conf.d/egx-gateway.conf

# The image's own default server listens for any host; the catch-all 404 above replaces it.
rm -f /etc/nginx/conf.d/default.conf

nginx -t
