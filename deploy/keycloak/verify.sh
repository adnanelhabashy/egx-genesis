#!/usr/bin/env bash
# Verifies a provisioned Keycloak realm against #222, ADR-0016, ADR-0027 and #192.
# Usage:
#   deploy/keycloak/verify.sh [--realm-file <path>]
#
# Environment:
#   KEYCLOAK_URL             Keycloak base URL (default: http://127.0.0.1:8080)
#   KEYCLOAK_ADMIN_USER      master-realm admin user (default: admin)
#   KEYCLOAK_ADMIN_PASSWORD  master-realm admin password (required)
#   PLATFORM_DOMAIN          expected platform domain for redirect/logout URIs (required)
#   REALM                    realm name when --realm-file is omitted (default: egx-genesis)
set -euo pipefail

realm_file=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    --realm-file)
      shift
      realm_file="${1:-}"
      [ -n "$realm_file" ] || { echo "verify.sh: --realm-file requires a path" >&2; exit 2; }
      ;;
    *)
      echo "usage: deploy/keycloak/verify.sh [--realm-file <path>]" >&2
      exit 2
      ;;
  esac
  shift
done

KEYCLOAK_URL="${KEYCLOAK_URL:-http://127.0.0.1:8080}"
KEYCLOAK_URL="${KEYCLOAK_URL%/}"
KEYCLOAK_ADMIN_USER="${KEYCLOAK_ADMIN_USER:-admin}"
: "${KEYCLOAK_ADMIN_PASSWORD:?KEYCLOAK_ADMIN_PASSWORD is required}"
: "${PLATFORM_DOMAIN:?PLATFORM_DOMAIN is required}"

CURL_OPTS=(--connect-timeout 5 --max-time 30)

jqr() {
  jq -r "$@" | tr -d '\r'
}

dump_keycloak_logs() {
  if command -v docker >/dev/null 2>&1; then
    echo "--- keycloak logs (tail 80) ---" >&2
    docker compose logs --no-color --tail=80 keycloak >&2 2>/dev/null || true
    echo "--- end keycloak logs ---" >&2
  fi
}

fail() {
  echo "verify.sh: $1" >&2
  dump_keycloak_logs
  exit 1
}

token=""
token_at=0
fetch_token() {
  curl -fsS "${CURL_OPTS[@]}" \
    -d "grant_type=password" \
    -d "client_id=admin-cli" \
    --data-urlencode "username=$KEYCLOAK_ADMIN_USER" \
    --data-urlencode "password=$KEYCLOAK_ADMIN_PASSWORD" \
    "$KEYCLOAK_URL/realms/master/protocol/openid-connect/token" | jqr '.access_token // empty'
}

wait_for_keycloak() {
  local attempt=1 max_attempts="${VERIFY_WAIT_ATTEMPTS:-15}"
  while [ "$attempt" -le "$max_attempts" ]; do
    if token=$(fetch_token 2>/dev/null) && [ -n "$token" ]; then
      token_at=$SECONDS
      return 0
    fi
    if [ "$attempt" -eq "$max_attempts" ]; then
      fail "timed out waiting for Keycloak admin token at $KEYCLOAK_URL after $((max_attempts * 2))s"
    fi
    attempt=$((attempt + 1))
    sleep 2
  done
}

refresh_token() {
  token=$(fetch_token) || fail "failed to obtain master admin token from $KEYCLOAK_URL"
  [ -n "$token" ] || fail "master admin token response was empty"
  token_at=$SECONDS
}
wait_for_keycloak

imported=false
cleanup() {
  if [ "$imported" = true ] && [ -n "${REALM:-}" ]; then
    if [ $((SECONDS - token_at)) -ge 40 ]; then
      refresh_token || true
    fi
    curl -fsS "${CURL_OPTS[@]}" -X DELETE -H "Authorization: Bearer $token" "$KEYCLOAK_URL/admin/realms/$REALM" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

new_uuid() {
  if [ -r /proc/sys/kernel/random/uuid ]; then
    tr -d '\r\n' < /proc/sys/kernel/random/uuid
  else
    openssl rand -hex 16 | tr -d '\r\n' | sed 's/\(........\)\(....\)\(....\)\(....\)\(............\)/\1-\2-\3-\4-\5/'
  fi
}

if [ -n "$realm_file" ]; then
  [ -r "$realm_file" ] || { echo "verify.sh: cannot read $realm_file" >&2; exit 1; }
  if grep -Eq '__[A-Z0-9_]+__' "$realm_file"; then
    echo "verify.sh: unrendered placeholder found in $realm_file" >&2
    exit 1
  fi

  REALM="egx-verify-$$-$RANDOM"
  # Rewrite flow IDs to fresh UUIDs so parallel or repeated verification runs never collide
  # on Keycloak's global authentication_flow PK, and drop any user ids.
  flow_map="{}"
  while IFS= read -r fid; do
    [ -n "$fid" ] || continue
    fresh=$(new_uuid)
    flow_map=$(jq -cn --argjson m "$flow_map" --arg k "$fid" --arg v "$fresh" '$m + {($k): $v}' | tr -d '\r')
  done < <(jqr '.authenticationFlows[]?.id // empty' "$realm_file")

  payload=$(jq -c --arg realm "$REALM" --argjson fmap "$flow_map" '
    .realm = $realm
    | if .authenticationFlows then
        .authenticationFlows |= map(if .id and $fmap[.id] then .id = $fmap[.id] else . end)
      else . end
    | if .clients then
        .clients |= map(if .authenticationFlowBindingOverrides then
            .authenticationFlowBindingOverrides |= with_entries(.value = ($fmap[.value] // .value))
          else . end)
      else . end
    | if .users then .users |= map(del(.id)) else . end
  ' "$realm_file")

  import_body_file=$(mktemp)
  status=$(printf '%s' "$payload" | curl -sS "${CURL_OPTS[@]}" --max-time 60 -o "$import_body_file" -w '%{http_code}' \
    -X POST \
    -H "Authorization: Bearer $token" \
    -H "Content-Type: application/json" \
    -d @- \
    "$KEYCLOAK_URL/admin/realms" || true)
  import_body=$(cat "$import_body_file" 2>/dev/null || true)
  rm -f "$import_body_file"
  if [ "$status" != "201" ]; then
    fail "realm import failed with HTTP ${status:-000}: $import_body"
  fi
  imported=true
else
  REALM="${REALM:-egx-genesis}"
fi

api_get() {
  if [ $((SECONDS - token_at)) -ge 40 ]; then
    refresh_token
  fi
  local body
  body=$(curl -fsS "${CURL_OPTS[@]}" -H "Authorization: Bearer $token" "$KEYCLOAK_URL/admin/realms/$REALM$1") \
    || fail "GET /admin/realms/$REALM$1 failed"
  printf '%s' "$body"
}

realm=$(api_get "")
jq -e --arg realm "$REALM" '.realm == $realm' <<<"$realm" >/dev/null || fail "realm $REALM missing"
jq -e '.browserFlow == "browser"' <<<"$realm" >/dev/null || fail "realm browserFlow must stay 'browser' for internal clients"
jq -e '(.ssoSessionIdleTimeout // 0) >= 28800 and (.ssoSessionMaxLifespan // 0) >= 28800' <<<"$realm" >/dev/null \
  || fail "SSO session idle/max must be >= 28800 s"
jq -e '(.revokeRefreshToken // false) == false' <<<"$realm" >/dev/null || fail "revokeRefreshToken must be false"
jq -e '.resetPasswordAllowed == true' <<<"$realm" >/dev/null || fail "resetPasswordAllowed must be true"
jq -e '.internationalizationEnabled == true and (.supportedLocales | (index("ar") != null and index("en") != null)) and .defaultLocale == "en"' <<<"$realm" >/dev/null \
  || fail "internationalization must enable ar/en with default en"
jq -e '.bruteForceProtected == true and .permanentLockout == true and .failureFactor == 5' <<<"$realm" >/dev/null \
  || fail "brute force protection settings mismatch"
jq -e --arg domain "$PLATFORM_DOMAIN" --arg smtpHost "${SMTP_HOST:-}" '
  .smtpServer as $s
  | (($s.host | type) == "string" and ($s.host | length > 0) and (($s.host | test("__[A-Z0-9_]+__")) | not))
  and ($smtpHost == "" or $s.host == $smtpHost)
  and $s.port == "587"
  and $s.from == ("no-reply@" + $domain)
  and $s.auth == "true"
  and $s.starttls == "true"
  and $s.ssl == "false"
  and (($s.user | type) == "string" and ($s.user | length > 0) and (($s.user | test("__[A-Z0-9_]+__")) | not))
' <<<"$realm" >/dev/null || fail "smtpServer configuration mismatch"

clients=$(api_get "/clients")
for cid in bff bff-external elsa-studio egx-directory egx-manage-users egx-keycloak-admin egx-user-status platform-internal; do
  jq -e --arg cid "$cid" 'map(.clientId) | index($cid) != null' <<<"$clients" >/dev/null || fail "$cid client missing"
done

flows=$(api_get "/authentication/flows")
partner_mfa_id=$(jqr '.[] | select(.alias == "browser-partner-mfa") | .id // empty' <<<"$flows")
[ -n "$partner_mfa_id" ] || fail "browser-partner-mfa flow missing"

# Internal BFF client: exact redirect URIs, backchannel logout, default browser flow, mappers.
jq -e --arg domain "$PLATFORM_DOMAIN" '
  (.[] | select(.clientId == "bff")) as $c
  | $c.publicClient == false
  and $c.serviceAccountsEnabled == false
  and $c.directAccessGrantsEnabled == false
  and (($c.authenticationFlowBindingOverrides.browser // "") == "")
  and ($c.redirectUris | all(contains("*") | not))
  and ($c.redirectUris | index("https://" + $domain + "/signin-oidc") != null)
  and ($c.redirectUris | index("https://hr." + $domain + "/signin-oidc") != null)
  and ($c.redirectUris | index("https://procurement." + $domain + "/signin-oidc") != null)
  and $c.attributes["backchannel.logout.url"] == ("https://" + $domain + "/bff/backchannel-logout")
  and $c.attributes["backchannel.logout.session.required"] == "true"
  and ($c.protocolMappers | any(.protocolMapper == "oidc-amr-mapper" and .config["id.token.claim"] == "true"))
  and ($c.protocolMappers | any(.name == "audience-bff" and .protocolMapper == "oidc-audience-mapper"))
  and ($c.protocolMappers | any(.name == "department" and .protocolMapper == "oidc-usermodel-attribute-mapper" and .config["id.token.claim"] == "true"))
  and ($c.protocolMappers | any(.name == "manager" and .protocolMapper == "oidc-usermodel-attribute-mapper" and .config["id.token.claim"] == "true"))
  and ($c.protocolMappers | any(.name == "groups" and .protocolMapper == "oidc-group-membership-mapper" and .config["id.token.claim"] == "true" and .config["access.token.claim"] == "true"))
' <<<"$clients" >/dev/null || fail "bff client configuration mismatch"

# External BFF client: binds browser-partner-mfa, Application URIs only, mappers.
jq -e --arg domain "$PLATFORM_DOMAIN" --arg fid "$partner_mfa_id" '
  (.[] | select(.clientId == "bff-external")) as $c
  | $c.publicClient == false
  and $c.serviceAccountsEnabled == false
  and $c.directAccessGrantsEnabled == false
  and $c.authenticationFlowBindingOverrides.browser == $fid
  and ($c.redirectUris | all(contains("*") | not))
  and ($c.redirectUris | index("https://" + $domain + "/signin-oidc") == null)
  and ($c.redirectUris | index("https://hr." + $domain + "/signin-oidc") != null)
  and ($c.redirectUris | index("https://procurement." + $domain + "/signin-oidc") != null)
  and ($c.protocolMappers | any(.protocolMapper == "oidc-amr-mapper" and .config["id.token.claim"] == "true"))
  and ($c.protocolMappers | any(.name == "audience-bff-external" and .protocolMapper == "oidc-audience-mapper"))
  and ($c.protocolMappers | any(.name == "department" and .protocolMapper == "oidc-usermodel-attribute-mapper" and .config["id.token.claim"] == "true"))
  and ($c.protocolMappers | any(.name == "manager" and .protocolMapper == "oidc-usermodel-attribute-mapper" and .config["id.token.claim"] == "true"))
  and ($c.protocolMappers | any(.name == "groups" and .protocolMapper == "oidc-group-membership-mapper" and .config["id.token.claim"] == "true" and .config["access.token.claim"] == "true"))
' <<<"$clients" >/dev/null || fail "bff-external client configuration mismatch"

# Elsa Studio client: default browser flow, groups mapper.
jq -e '
  (.[] | select(.clientId == "elsa-studio")) as $c
  | (($c.authenticationFlowBindingOverrides.browser // "") == "")
  and ($c.protocolMappers | any(.name == "groups" and .protocolMapper == "oidc-group-membership-mapper" and .config["id.token.claim"] == "true" and .config["access.token.claim"] == "true"))
' <<<"$clients" >/dev/null || fail "elsa-studio client configuration mismatch"

# Partner MFA flow executions.
executions=$(api_get "/authentication/flows/browser-partner-mfa/executions")
jq -e '
  any(.[]; .displayName == "browser-partner-mfa otp" and .requirement == "CONDITIONAL")
  and any(.[]; .providerId == "auth-otp-form" and .requirement == "REQUIRED" and .level == 2)
  and any(.[]; .displayName == "browser-partner-mfa staff" and .requirement == "CONDITIONAL")
  and any(.[]; .providerId == "deny-access-authenticator" and .requirement == "REQUIRED" and .level == 2)
' <<<"$executions" >/dev/null || fail "browser-partner-mfa executions mismatch"
# The completed OTP step is what puts amr=otp in the ID token; Personal API Tokens need it (#476).
otp_config_id=$(jqr '.[] | select(.providerId == "auth-otp-form") | .authenticationConfig // empty' <<<"$executions")
[ -n "$otp_config_id" ] || fail "the OTP form has no authenticator reference"
jq -e '.config["default.reference.value"] == "otp" and (.config["default.reference.maxAge"] | tonumber) > 0' \
  <<<"$(api_get "/authentication/config/$otp_config_id")" >/dev/null || fail "OTP authenticator reference mismatch"

# Partner MFA (#480): partner_id must be declared for admins only, and the profile must not let
# users edit undeclared attributes.
user_profile=$(api_get "/users/profile")
jq -e '
  ((.unmanagedAttributePolicy // "") as $policy | ($policy == "" or $policy == "ADMIN_EDIT" or $policy == "ADMIN_VIEW"))
  and ([.attributes[] | select(.name == "partner_id")] as $partner
    | ($partner | length) == 1
      and (($partner[0].permissions.view // []) | (index("admin") != null and index("user") == null))
      and (($partner[0].permissions.edit // []) | (index("admin") != null and index("user") == null)))
' <<<"$user_profile" >/dev/null \
  || fail "partner_id must be declared in the user profile for admins only, and unmanagedAttributePolicy must not let users edit attributes"

# egx-admins group and realm role mapping.
admin_group=$(api_get "/groups?search=egx-admins&exact=true")
admin_group_id=$(jqr '.[] | select(.name == "egx-admins") | .id // empty' <<<"$admin_group")
[ -n "$admin_group_id" ] || fail "egx-admins group missing"
group_roles=$(api_get "/groups/$admin_group_id/role-mappings/realm")
jq -e 'any(.[]; .name == "egx-admins")' <<<"$group_roles" >/dev/null || fail "egx-admins group missing egx-admins realm role"

# LDAP federation and mappers.
components=$(api_get "/components")
ldap_id=$(jqr '.[] | select(.name == "egx-ad" and .providerId == "ldap" and .providerType == "org.keycloak.storage.UserStorageProvider") | .id // empty' <<<"$components")
[ -n "$ldap_id" ] || fail "egx-ad LDAP provider missing"
jq -e --arg id "$ldap_id" --arg ldapHost "${LDAP_HOST:-}" '
  (.[] | select(.id == $id)) as $c
  | $c.config.vendor[0] == "ad"
  and $c.config.editMode[0] == "READ_ONLY"
  and (($c.config.connectionUrl[0] | startswith("ldaps://")) and (($c.config.connectionUrl[0] | test("__[A-Z0-9_]+__")) | not))
  and ($ldapHost == "" or $c.config.connectionUrl[0] == ("ldaps://" + $ldapHost + ":636"))
  and (($c.config.bindDn[0] | length > 0) and (($c.config.bindDn[0] | test("__[A-Z0-9_]+__")) | not))
  and (($c.config.usersDn[0] | length > 0) and (($c.config.usersDn[0] | test("__[A-Z0-9_]+__")) | not))
  and $c.config.fullSyncPeriod[0] == "86400"
  and $c.config.changedSyncPeriod[0] == "3600"
  and $c.config.batchSizeForSync[0] == "1000"
' <<<"$components" >/dev/null || fail "egx-ad LDAP config mismatch"

for attr in department manager; do
  jq -e --arg pid "$ldap_id" --arg attr "$attr" '
    any(.[]; .parentId == $pid and .name == $attr and .providerId == "user-attribute-ldap-mapper"
      and .config["read.only"][0] == "true"
      and .config["user.model.attribute"][0] == $attr
      and .config["ldap.attribute"][0] == $attr)
  ' <<<"$components" >/dev/null || fail "LDAP user-attribute mapper $attr mismatch"
done

jq -e --arg pid "$ldap_id" '
  any(.[]; .parentId == $pid and .providerId == "group-ldap-mapper"
    and .config.mode[0] == "READ_ONLY"
    and .config["membership.ldap.attribute"][0] == "member"
    and (.config["groups.dn"][0] | length > 0 and (test("__[A-Z0-9_]+__") | not)))
' <<<"$components" >/dev/null || fail "LDAP group mapper mismatch"

# Service accounts hold only their listed realm-management roles and no realm roles.
rm_id=$(jqr '.[] | select(.clientId == "realm-management") | .id // empty' <<<"$clients")
[ -n "$rm_id" ] || fail "realm-management client missing"

check_sa() {
  local sa_user="$1" expected_json="$2"
  local user_id mappings
  user_id=$(api_get "/users?username=${sa_user}&exact=true" | jqr '.[0].id // empty')
  [ -n "$user_id" ] || fail "service account user $sa_user missing"
  mappings=$(api_get "/users/$user_id/role-mappings")
  jq -e --arg rm "$rm_id" --argjson expected "$expected_json" '
    ((.realmMappings // []) | length == 0)
    and ((.clientMappings // {} | with_entries(select(.value.id != $rm)) | length) == 0)
    and (((.clientMappings["realm-management"].mappings // []) | map(.name) | sort) == ($expected | sort))
  ' <<<"$mappings" >/dev/null || fail "service account $sa_user roles mismatch"
}

check_sa "service-account-egx-directory" '["view-users"]'
check_sa "service-account-egx-manage-users" '["view-users","manage-users"]'
check_sa "service-account-egx-keycloak-admin" '["view-clients","manage-clients"]'
check_sa "service-account-egx-user-status" '["view-users","view-realm","view-events"]'
check_sa "service-account-platform-internal" '[]'

echo "verify.sh: ok"
