#!/usr/bin/env bash
# Deploy one application host (ADR-0044): take it out of the load balancer, bring the Compose
# stack up, health-check it, then return it to service.
#
#   deploy-host.sh <host-name> <api-address> [--status]
#
# Idempotent: on an unchanged host the stack is left exactly as it is, and the host is drained
# and returned without a container being replaced. A failure leaves the host out of service.
#
# Environment (docs/deployment.md):
#   EGX_TRANSPORT      ssh (default) or local; local runs the stack on this machine, which is
#                      how the two-host proof simulates hosts on one Docker engine
#   EGX_SSH_USER       ssh account on the hosts (default deploy)
#   EGX_DIR            checkout on the host (default /opt/egx-genesis)
#   EGX_ENV_FILE       stack environment on the host (default $EGX_DIR/deploy/.env)
#   EGX_ENV_DIR        directory of <host>.env files, for the local proof
#   EGX_PROJECT_NAME   Compose project (default egx-genesis, or egx-<host> when local)
#   EGX_PROJECT_PREFIX local project prefix (default egx), used in the two-host proof
#   EGX_PULL           pull images first (default: yes over SSH)
#   EGX_LB_TRANSPORT   ssh or local (default: EGX_TRANSPORT)
#   EGX_LB_ADDRESS     ssh target of the load balancer, when EGX_LB_TRANSPORT=ssh
#   EGX_LB_CONTAINER   load balancer container (default egx-lb)
#   EGX_SOCKET         its admin socket (default /tmp/egx-haproxy-admin.sock)
set -euo pipefail

host=${1:?usage: deploy-host.sh <host-name> <api-address>}
address=${2:?usage: deploy-host.sh <host-name> <api-address>}
mode=${3:-deploy}
repo=$(cd "$(dirname "$0")/.." && pwd)

transport=${EGX_TRANSPORT:-ssh}
EGX_SSH_USER=${EGX_SSH_USER:-deploy}
if [[ $transport == local ]]; then
    target=local
    dir=${EGX_DIR:-$repo}
    project=${EGX_PROJECT_NAME:-${EGX_PROJECT_PREFIX:-egx}-$host}
else
    target=${address%%:*}
    dir=${EGX_DIR:-/opt/egx-genesis}
    project=${EGX_PROJECT_NAME:-egx-genesis}
fi
env_file=${EGX_ENV_DIR:+$EGX_ENV_DIR/$host.env}
env_file=${env_file:-${EGX_ENV_FILE:-$dir/deploy/.env}}

if [[ -n ${EGX_PULL:-} ]]; then pull=$EGX_PULL
elif [[ $transport == ssh || -n ${EGX_REGISTRY:-} ]]; then pull=1
else pull=0; fi

if [[ ${EGX_LB_TRANSPORT:-$transport} == local ]]; then
    lb_target=local
else
    lb_target=${EGX_LB_ADDRESS:?EGX_LB_ADDRESS is required when the load balancer is reached over ssh}
fi
lb_container=${EGX_LB_CONTAINER:-egx-lb}
lb_socket=${EGX_SOCKET:-/tmp/egx-haproxy-admin.sock}
drain_timeout=${EGX_DRAIN_TIMEOUT:-30}
health_timeout=${EGX_HEALTH_TIMEOUT:-300}
# A job that finishes. `up --wait` reports a finished container as a failure, so it runs on its own.
one_shot_service=seaweedfs-init
ready_timeout=${EGX_READY_TIMEOUT:-60}

log() { printf '[%s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }

run_on() {
    local on=$1
    shift
    if [[ $on == local ]]; then
        "$@"
    else
        # SSH runs the command through the remote shell. Quote each argument for that shell.
        local command="" arg
        for arg in "$@"; do
            command+=" '${arg//\'/\'\\\'\'}'"
        done
        ssh -o BatchMode=yes -o ConnectTimeout=10 -- "$EGX_SSH_USER@$on" "$command"
    fi
}

compose() {
    run_on "$target" docker compose --project-name "$project" --env-file "$env_file" \
        -f "$dir/deploy/compose.yml" "$@"
}

lb_admin() {
    printf '%s\n' "$1" |
        run_on "$lb_target" docker exec -i "$lb_container" socat -T1 stdio "UNIX-CONNECT:$lb_socket"
}

# "<backend>/<server> <status> <sessions>" for every server this host has in the load balancer.
lb_servers() {
    lb_admin "show stat" | awk -F, -v host="${1:-}" -f "$repo/deploy/lb/stat.awk"
}

wait_for() {  # wait_for <what> <seconds> <command...>
    local what=$1 seconds=$2
    shift 2
    local deadline=$(( SECONDS + seconds ))
    until "$@"; do
        if (( SECONDS >= deadline )); then
            log "timed out after ${seconds}s waiting for $what"
            return 1
        fi
        sleep 1
    done
}

# Maintenance excludes the host even when it was already DOWN. Existing requests can finish.
status_is_maintenance() {
    local rows
    rows=$(lb_servers "$host") || return 1
    [[ -n $rows ]] && awk '$2 != "MAINT" { exit 1 }' <<< "$rows"
}

# No session left, so nothing is in flight when the containers are replaced.
no_sessions() {
    local rows
    rows=$(lb_servers "$host") || return 1
    [[ -n $rows ]] && awk '$3 != "0" { exit 1 }' <<< "$rows"
}

# Every service that has a health check answers it. Compose already waited for this, so a
# failure here means a container went unhealthy again after it first came up.
healthy() {
    local rows
    rows=$(compose ps --status running --format '{{.Service}}:{{.Health}}') || return 1
    for service in $required_services; do
        grep -q "^$service:healthy$" <<< "$rows" || return 1
    done
}

# The load balancer's own checks pass, so the host is taking traffic again.
in_service() {
    local rows
    rows=$(lb_servers "$host") || return 1
    [[ -n $rows ]] || return 1
    awk '$2 != "UP" { exit 1 }' <<< "$rows"
}

set_server_state() {
    local state=$1 server reply failed=0
    for server in $servers; do
        if ! reply=$(lb_admin "set server $server state $state") || [[ -n $reply ]]; then
            log "load balancer rejected $state for $server: $reply" >&2
            failed=1
        fi
    done
    return "$failed"
}

rows=$(lb_servers) || exit 2
servers=$(awk -F '[ /]+' -v host="$host" '$2 == host { print $1 "/" $2 }' <<< "$rows")
if [[ -z $servers ]]; then
    log "the load balancer has no server named $host"
    exit 2
fi
if [[ $mode == --status ]]; then
    in_service && exit 0
    exit 1
fi

# Fail before changing routing if the host configuration is invalid or a backend has no peer.
services=$(compose config --services)
# This script always has a second host. A Mayan on each would split the documents between them.
if grep -qx mayan <<< "$services"; then
    log "MAYAN_MODE=included is for one Genesis server: use external (one Mayan for all hosts) or off" >&2
    exit 1
fi
required_services=$(grep -vx "$one_shot_service" <<< "$services")
rows=$(lb_servers)
if ! awk -v host="$host" -F '[ /]+' '
    $2 == host { required[$1] = 1; found = 1 }
    $2 != host && $3 == "UP" { available[$1] = 1 }
    END {
        if (!found) exit 1
        for (backend in required) if (!available[backend]) exit 1
    }
' <<< "$rows"; then
    log "cannot drain $host: a backend has no other healthy server" >&2
    exit 1
fi
cleanup() {
    if set_server_state maint && status_is_maintenance; then
        log "$host stays out of service until a deploy succeeds"
    else
        log "could not confirm that $host is out of service" >&2
    fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

log "draining $host from the load balancer: $servers"
set_server_state maint
wait_for "$host to be drained" "$drain_timeout" status_is_maintenance
wait_for "$host to finish in-flight requests" "$drain_timeout" no_sessions

log "deploying $host"
if (( pull )); then compose pull; fi
# shellcheck disable=SC2086 # service names, one word each
compose up -d --remove-orphans --wait --wait-timeout "$health_timeout" $required_services
compose run --rm -T "$one_shot_service" < /dev/null

log "health-checking $host"
wait_for "$host to report healthy" "$health_timeout" healthy

log "returning $host to service"
set_server_state ready
wait_for "$host to pass the load balancer health checks" "$ready_timeout" in_service

trap - EXIT INT TERM
log "$host is deployed and in service"
