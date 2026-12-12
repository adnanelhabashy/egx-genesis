#!/usr/bin/env bash
# Elsa_route_absent_in_production (#214, ADR-0035): render.sh adds the /studio/ ACL only when
# EGX_STUDIO_ENABLED=true; /elsa stays on the Application host and never appears on the LB.
set -euo pipefail
cd "$(dirname "$0")/../.."

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

mkdir -p "$work/bin"
cat > "$work/bin/haproxy" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
config=""
while [ "$#" -gt 0 ]; do
    if [ "$1" = "-f" ]; then config=$2; shift 2; else shift; fi
done
[ -n "$config" ] || { echo "fake haproxy: missing -f" >&2; exit 1; }
cp "$config" "$CAPTURED_CONFIG"
EOF
chmod +x "$work/bin/haproxy"

# Flag unset (the production default): no is_studio ACL, no Studio backend, no /elsa.
env -u EGX_STUDIO_ENABLED PATH="$work/bin:$PATH" CAPTURED_CONFIG="$work/prod.cfg" \
    EGX_HOSTS="h1=10.0.0.11:8080,10.0.0.11:8081" EGX_SOCKET="$work/admin.sock" \
    sh deploy/lb/render.sh
if grep -Eq "is_studio|backend studio|/elsa" "$work/prod.cfg"; then
    echo "production config routes Studio or Elsa:" >&2
    cat "$work/prod.cfg" >&2
    exit 1
fi

# Dev/test flag on: /studio/ is routed; /elsa is still never a load-balancer route.
EGX_STUDIO_ENABLED=true PATH="$work/bin:$PATH" CAPTURED_CONFIG="$work/dev.cfg" \
    EGX_HOSTS="h1=10.0.0.11:8080,10.0.0.11:8081,10.0.0.11:8082" EGX_SOCKET="$work/admin.sock" \
    sh deploy/lb/render.sh
grep -q "acl is_studio path /studio" "$work/dev.cfg"
grep -q "acl is_studio path_beg /studio/" "$work/dev.cfg"
grep -q "use_backend studio if is_studio" "$work/dev.cfg"
if grep -q "/elsa" "$work/dev.cfg"; then
    echo "dev config must not route /elsa on the load balancer" >&2
    exit 1
fi

echo "Elsa_route_absent_in_production: ok"
