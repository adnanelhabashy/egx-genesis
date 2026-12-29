#!/usr/bin/env bash
# Issue #97: drive the API demo disclosure as a human would with curl and jq.
#
# Expects an Application whose three Disclosure steps are assigned to the requester (so the
# token holder who starts the Disclosure is the assignee of all three tasks) and a Personal
# API Token whose holder is a Member holding its Operator role: the start, submit, approve
# and accept invoke grants plus the Disclosure entity permissions. The three steps are
# performed by the same token holder, so that role covers all three step outcomes. The
# `web/tests/api-demo.mjs` demo creates such an Application for this script.
# The token needs the records:write scope; records:read cannot start or complete steps.
#
# Usage:
#   EGX_BASE_URL=https://<slug>.dev.localhost:5235 EGX_TOKEN=<token> scripts/demo-api.sh
# On Linux, export CURL_CA_BUNDLE to the caFile field of `try-it.sh --keep`'s
# DISCLOSURE_STACK line so curl trusts the temporary dev CA.
# Optional: EGX_APP_SLUG overrides the slug derived from EGX_BASE_URL's first host label.
# Prints three revision=<n> lines, then openapi=<url> and docs=<url>.
set -euo pipefail

: "${EGX_BASE_URL:?EGX_BASE_URL is required}"
: "${EGX_TOKEN:?EGX_TOKEN is required}"

command -v curl >/dev/null 2>&1 || { echo "demo-api.sh needs curl" >&2; exit 2; }
command -v jq >/dev/null 2>&1 || { echo "demo-api.sh needs jq" >&2; exit 2; }

base=${EGX_BASE_URL%/}
host=${base#*://}
host=${host%%/*}
host=${host%%:*}
app=${EGX_APP_SLUG:-${host%%.*}}
if [[ -z "$app" ]]; then
  echo "demo-api.sh could not derive the Application slug from EGX_BASE_URL" >&2
  exit 2
fi

HTTP_STATUS=""
HTTP_BODY=""

new_uuid() {
  if command -v uuidgen >/dev/null 2>&1; then
    uuidgen | tr 'A-Z' 'a-z'
  else
    od -An -N16 -tx1 /dev/urandom | tr -d ' \n' \
      | sed -E 's/(.{8})(.{4})(.{4})(.{4})(.{12})/\1-\2-\3-\4-\5/'
  fi
}

# The token reaches curl only through a config on stdin, never through argv (ps cannot see it).
api() { # method url body idempotencyKey
  local method=$1 url=$2 body=${3:-} idem=${4:-}
  local args=(-sS --config - --request "$method" --header "Content-Type: application/json"
    --write-out $'\n%{http_code}')
  if [[ -n "$idem" ]]; then
    args+=(--header "Idempotency-Key: $idem")
  fi
  if [[ -n "$body" ]]; then
    args+=(--data-binary "$body")
  fi
  local output
  if ! output=$(printf 'header = "Authorization: Bearer %s"\n' "$EGX_TOKEN" | curl "${args[@]}" "$url"); then
    HTTP_STATUS=000
    HTTP_BODY=""
    return 1
  fi
  HTTP_STATUS=${output##*$'\n'}
  HTTP_BODY=${output%$'\n'*}
  [[ "$HTTP_STATUS" =~ ^[0-9]{3}$ ]] || return 1
  return 0
}

start_id=$(new_uuid)
start_body=$(jq -n --arg id "$start_id" \
  '{startId:$id,data:{title:"Demo API disclosure",amount:1250000.5}}')
start_key="demo-start-$start_id"
if ! api POST "$base/api/runtime/$app/v1/disclosures" "$start_body" "$start_key"; then
  echo "demo-api.sh: the start request failed" >&2
  exit 1
fi
if [[ "$HTTP_STATUS" != "202" ]]; then
  echo "demo-api.sh: the start request returned HTTP $HTTP_STATUS" >&2
  exit 1
fi
record_id=$(printf '%s' "$HTTP_BODY" | jq -r '.recordId // empty')
if [[ -z "$record_id" ]]; then
  echo "demo-api.sh: the start response has no recordId" >&2
  exit 1
fi

step() { # action path outcome
  local path=$1 outcome=$2
  local body key attempt revision
  body=$(jq -n --arg outcome "$outcome" '{revision:1,outcome:$outcome,data:{}}')
  key="demo-$path-$record_id"
  attempt=0
  while (( attempt < 120 )); do
    if ! api POST "$base/api/runtime/$app/v1/disclosures/$record_id/$path" "$body" "$key"; then
      echo "demo-api.sh: the $path step request failed" >&2
      exit 1
    fi
    if [[ "$HTTP_STATUS" == "200" ]]; then
      revision=$(printf '%s' "$HTTP_BODY" | jq -r '.revision // empty')
      if [[ -z "$revision" ]]; then
        echo "demo-api.sh: the $path step answered 200 without a revision" >&2
        exit 1
      fi
      printf 'revision=%s\n' "$revision"
      return 0
    fi
    if [[ "$HTTP_STATUS" == "404" || "$HTTP_STATUS" == "409" ]]; then
      sleep 1
      attempt=$((attempt + 1))
      continue
    fi
    echo "demo-api.sh: the $path step returned HTTP $HTTP_STATUS" >&2
    exit 1
  done
  echo "demo-api.sh: the $path step did not become available" >&2
  exit 1
}

step submit Submit
step approve Accept
step accept Accept

printf 'openapi=%s\n' "$base/api/runtime/$app/v1/openapi.json"
printf 'docs=%s\n' "$base/api/runtime/$app/v1/docs"
