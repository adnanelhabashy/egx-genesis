#!/usr/bin/env bash
# Roll the stack out to every application host, one host at a time (ADR-0044): drain, deploy,
# health-check, continue. Stops at the first host that fails, leaving that host out of service
# and every earlier host on the new version.
#
#   EGX_HOSTS="h1=10.0.0.11:8080,10.0.0.11:8081 h2=10.0.0.12:8080,10.0.0.12:8081" scripts/deploy.sh
#
# The addresses are where the load balancer reaches each host's API and Runtime ports. Safe to
# run repeatedly; docs/deployment.md lists the rest of the environment.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)

: "${EGX_HOSTS:?set EGX_HOSTS to \"name=api-address,runtime-address ...\"}"

available=()
unavailable=()
for entry in $EGX_HOSTS; do
    name=${entry%%=*}
    addresses=${entry#*=}
    api_address=${addresses%%,*}
    runtime_and_studio=${addresses#*,}
    if [[ ! $name =~ ^[a-zA-Z0-9_-]+$ || -z $api_address || $api_address == "$addresses" || -z ${runtime_and_studio%%,*} ]]; then
        echo "EGX_HOSTS entry '$entry' is not name=api-address,runtime-address" >&2
        exit 1
    fi
    if "$here/deploy/deploy-host.sh" "$name" "$api_address" --status; then
        available+=("$entry")
    else
        status=$?
        (( status == 1 )) || exit "$status"
        unavailable+=("$entry")
    fi
done

# Repair a failed host while its peer is still serving. The per-host script rechecks the
# available peer immediately before draining, including on a direct per-host invocation.
for entry in ${unavailable[@]+"${unavailable[@]}"} ${available[@]+"${available[@]}"}; do
    name=${entry%%=*}
    addresses=${entry#*=}
    echo "==> $name"
    "$here/deploy/deploy-host.sh" "$name" "${addresses%%,*}"
done

echo "every host is deployed and in service"
