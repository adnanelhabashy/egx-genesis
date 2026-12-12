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

# Expand-then-contract (ADR-0044): apply the versioned platform migrations and Elsa/Quartz
# migrations once, from one host, before draining any host. Destructive contract changes ship
# only after no host runs the previous version.
first=${unavailable[0]:-${available[0]:-}}
first_name=${first%%=*}
first_api=${first#*=}
first_api=${first_api%%,*}
if [[ ${EGX_TRANSPORT:-ssh} == local ]]; then
    migrate_target=local
    migrate_dir=${EGX_DIR:-$here}
    migrate_project=${EGX_PROJECT_NAME:-${EGX_PROJECT_PREFIX:-egx}-$first_name}
else
    migrate_target=${EGX_SSH_USER:-deploy}@${first_api%%:*}
    migrate_dir=${EGX_DIR:-/opt/egx-genesis}
    migrate_project=${EGX_PROJECT_NAME:-egx-genesis}
fi
migrate_env=${EGX_ENV_DIR:+$EGX_ENV_DIR/$first_name.env}
migrate_env=${migrate_env:-${EGX_ENV_FILE:-$migrate_dir/deploy/.env}}

echo "==> migrating the database via $first_name"
if [[ $migrate_target == local ]]; then
    docker compose --project-name "$migrate_project" --env-file "$migrate_env" \
        -f "$migrate_dir/deploy/compose.yml" run --rm --no-deps worker migrate
else
    # Quote each argument for the remote shell, as deploy-host.sh does.
    migrate_cmd=""
    for arg in docker compose --project-name "$migrate_project" --env-file "$migrate_env" \
        -f "$migrate_dir/deploy/compose.yml" run --rm --no-deps worker migrate; do
        migrate_cmd+=" '${arg//\'/\'\\\'\'}'"
    done
    ssh -o BatchMode=yes -o ConnectTimeout=10 -- "$migrate_target" "$migrate_cmd"
fi

# Repair a failed host while its peer is still serving. The per-host script rechecks the
# available peer immediately before draining, including on a direct per-host invocation.
for entry in ${unavailable[@]+"${unavailable[@]}"} ${available[@]+"${available[@]}"}; do
    name=${entry%%=*}
    addresses=${entry#*=}
    echo "==> $name"
    "$here/deploy/deploy-host.sh" "$name" "${addresses%%,*}"
done

echo "every host is deployed and in service"
