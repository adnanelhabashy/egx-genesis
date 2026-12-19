#!/bin/sh
# Renders deploy/keycloak/realm.template.json for one environment from environment variables
# populated by the deployment's secret provider (ADR-0039, #222).
# Writes only to stdout or $EGX_REALM_FILE, never into the template itself.
set -eu

: "${PLATFORM_DOMAIN:?PLATFORM_DOMAIN is required}"
: "${BFF_CLIENT_SECRET:?BFF_CLIENT_SECRET is required}"
: "${BFF_EXTERNAL_CLIENT_SECRET:?BFF_EXTERNAL_CLIENT_SECRET is required}"
: "${ELSA_STUDIO_CLIENT_SECRET:?ELSA_STUDIO_CLIENT_SECRET is required}"
: "${EGX_DIRECTORY_CLIENT_SECRET:?EGX_DIRECTORY_CLIENT_SECRET is required}"
: "${EGX_MANAGE_USERS_CLIENT_SECRET:?EGX_MANAGE_USERS_CLIENT_SECRET is required}"
: "${EGX_KEYCLOAK_ADMIN_CLIENT_SECRET:?EGX_KEYCLOAK_ADMIN_CLIENT_SECRET is required}"
: "${EGX_USER_STATUS_CLIENT_SECRET:?EGX_USER_STATUS_CLIENT_SECRET is required}"
: "${PLATFORM_INTERNAL_CLIENT_SECRET:?PLATFORM_INTERNAL_CLIENT_SECRET is required}"
: "${LDAP_HOST:?LDAP_HOST is required}"
: "${LDAP_BIND_DN:?LDAP_BIND_DN is required}"
: "${LDAP_BIND_CREDENTIAL:?LDAP_BIND_CREDENTIAL is required}"
: "${LDAP_USERS_DN:?LDAP_USERS_DN is required}"
: "${LDAP_GROUPS_DN:?LDAP_GROUPS_DN is required}"
: "${SMTP_HOST:?SMTP_HOST is required}"
: "${SMTP_PASSWORD:?SMTP_PASSWORD is required}"
SMTP_USER="${SMTP_USER:-no-reply}"
export SMTP_USER

script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
template="$script_dir/realm.template.json"

# Escape \, &, | for sed replacement, and JSON-escape \ and " so secrets with special
# characters cannot corrupt the rendered JSON.
esc() {
    if [ "$(printf '%s' "$1" | wc -l)" -gt 0 ]; then
        echo "render.sh: newline is not allowed in template values" >&2
        exit 1
    fi
    printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g' -e 's/[\\&|]/\\&/g'
}

render() {
    sed -e "s|__PLATFORM_DOMAIN__|$(esc "$PLATFORM_DOMAIN")|g" \
        -e "s|__BFF_CLIENT_SECRET__|$(esc "$BFF_CLIENT_SECRET")|g" \
        -e "s|__BFF_EXTERNAL_CLIENT_SECRET__|$(esc "$BFF_EXTERNAL_CLIENT_SECRET")|g" \
        -e "s|__ELSA_STUDIO_CLIENT_SECRET__|$(esc "$ELSA_STUDIO_CLIENT_SECRET")|g" \
        -e "s|__EGX_DIRECTORY_CLIENT_SECRET__|$(esc "$EGX_DIRECTORY_CLIENT_SECRET")|g" \
        -e "s|__EGX_MANAGE_USERS_CLIENT_SECRET__|$(esc "$EGX_MANAGE_USERS_CLIENT_SECRET")|g" \
        -e "s|__EGX_KEYCLOAK_ADMIN_CLIENT_SECRET__|$(esc "$EGX_KEYCLOAK_ADMIN_CLIENT_SECRET")|g" \
        -e "s|__EGX_USER_STATUS_CLIENT_SECRET__|$(esc "$EGX_USER_STATUS_CLIENT_SECRET")|g" \
        -e "s|__PLATFORM_INTERNAL_CLIENT_SECRET__|$(esc "$PLATFORM_INTERNAL_CLIENT_SECRET")|g" \
        -e "s|__LDAP_HOST__|$(esc "$LDAP_HOST")|g" \
        -e "s|__LDAP_BIND_DN__|$(esc "$LDAP_BIND_DN")|g" \
        -e "s|__LDAP_BIND_CREDENTIAL__|$(esc "$LDAP_BIND_CREDENTIAL")|g" \
        -e "s|__LDAP_USERS_DN__|$(esc "$LDAP_USERS_DN")|g" \
        -e "s|__LDAP_GROUPS_DN__|$(esc "$LDAP_GROUPS_DN")|g" \
        -e "s|__SMTP_HOST__|$(esc "$SMTP_HOST")|g" \
        -e "s|__SMTP_USER__|$(esc "$SMTP_USER")|g" \
        -e "s|__SMTP_PASSWORD__|$(esc "$SMTP_PASSWORD")|g" \
        "$template"
}

if [ -n "${EGX_REALM_FILE:-}" ]; then
    if [ "$EGX_REALM_FILE" = "$template" ]; then
        echo "render.sh: EGX_REALM_FILE must not overwrite the template" >&2
        exit 1
    fi
    render > "$EGX_REALM_FILE"
else
    render
fi
