#!/bin/sh
# Renders the Partner Endpoint gateway (ADR-0019, ADR-0042, issue #96) to stdout.
# The operator writes it to /etc/nginx/nginx.conf and validates it:
#   sh deploy/gateway/partner/render.sh > /etc/nginx/nginx.conf && nginx -t -c /etc/nginx/nginx.conf
#
#   EGX_GATEWAY_UPSTREAM   host:port of the internal load balancer (required)
#   EGX_GATEWAY_SOURCES    comma-separated CIDRs of allowed partner networks (required)
#   EGX_GATEWAY_CERT       TLS certificate path inside the container (required)
#   EGX_GATEWAY_KEY        TLS key path inside the container (required)
#   EGX_GATEWAY_IP_RATE    per-IP nginx rate, e.g. 30r/s (required)
#   EGX_GATEWAY_IP_BURST   per-IP burst integer, e.g. 60 (required)
#
# No hostname or address of its own lives in this file (ADR-0039).
set -eu
set -f

dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)

: "${EGX_GATEWAY_UPSTREAM:?EGX_GATEWAY_UPSTREAM is required, e.g. 10.0.0.20:8080}"
: "${EGX_GATEWAY_SOURCES:?EGX_GATEWAY_SOURCES is required, e.g. 10.10.0.0/16,10.20.0.0/16}"
: "${EGX_GATEWAY_CERT:?EGX_GATEWAY_CERT is required, e.g. /etc/egx/partner.crt}"
: "${EGX_GATEWAY_KEY:?EGX_GATEWAY_KEY is required, e.g. /etc/egx/partner.key}"
: "${EGX_GATEWAY_IP_RATE:?EGX_GATEWAY_IP_RATE is required, e.g. 30r/s}"
: "${EGX_GATEWAY_IP_BURST:?EGX_GATEWAY_IP_BURST is required, e.g. 60}"

# One bad character in a value would break the configuration or inject directives.
require() {
    case "$2" in
        ""|*[!a-zA-Z0-9._:/-]*) echo "partner gateway: invalid $1 '$2'" >&2; exit 1 ;;
    esac
}
require EGX_GATEWAY_UPSTREAM "$EGX_GATEWAY_UPSTREAM"
require EGX_GATEWAY_CERT "$EGX_GATEWAY_CERT"
require EGX_GATEWAY_KEY "$EGX_GATEWAY_KEY"
require EGX_GATEWAY_IP_RATE "$EGX_GATEWAY_IP_RATE"
case "$EGX_GATEWAY_IP_BURST" in
    *[!0-9]*) echo "partner gateway: invalid EGX_GATEWAY_IP_BURST '$EGX_GATEWAY_IP_BURST'" >&2; exit 1 ;;
esac

sources=$(printf '%s' "$EGX_GATEWAY_SOURCES" | tr ',' ' ')
allow_lines=""
count=0
for source in $sources; do
    case "$source" in
        ""|*[!0-9a-fA-F.:/]*) echo "partner gateway: invalid source '$source'" >&2; exit 1 ;;
    esac
    if [ "$count" -eq 0 ]; then
        allow_lines="        allow $source;"
    else
        allow_lines="$allow_lines
        allow $source;"
    fi
    count=$((count + 1))
done
[ "$count" -gt 0 ] || { echo "partner gateway: EGX_GATEWAY_SOURCES names no source" >&2; exit 1; }

sed \
    -e "s|@UPSTREAM@|$EGX_GATEWAY_UPSTREAM|g" \
    -e "s|@CERT@|$EGX_GATEWAY_CERT|g" \
    -e "s|@KEY@|$EGX_GATEWAY_KEY|g" \
    -e "s|@IP_RATE@|$EGX_GATEWAY_IP_RATE|g" \
    -e "s|@IP_BURST@|$EGX_GATEWAY_IP_BURST|g" \
    "$dir/nginx.conf.template" |
while IFS= read -r line || [ -n "$line" ]; do
    case "$line" in
        "@ALLOW@") printf '%s\n' "$allow_lines" ;;
        *) printf '%s\n' "$line" ;;
    esac
done
