#!/usr/bin/env bash
# Deploy one application host (ADR-0044): take it out of the load balancer, bring the Compose
# stack up, health-check it, then return it to service.
#
#   deploy-host.sh <host-name> <api-address>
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
#   EGX_PULL           pull images first (default: yes when EGX_REGISTRY is set)
#   EGX_LB_TRANSPORT   ssh or local (default: EGX_TRANSPORT)
#   EGX_LB_ADDRESS     ssh target of the load balancer, when EGX_LB_TRANSPORT=ssh
#   EGX_LB_CONTAINER   load balancer container (default egx-lb)
#   EGX_SOCKET         its admin socket (default /tmp/egx-haproxy-admin.sock)
set -euo pipefail

host=${1:?usage: deploy-host.sh <host-name> <api-address>}
address=${2:?usage: deploy-host.sh <host-name> <api-address>}
repo=$(cd "$(dirname "$0")/.." && pwd)

transport=${EGX_TRANSPORT:-ssh}
if [[ $transport == local ]]; then
    target=local
    dir=${EGX_DIR:-$repo}
    project=${EGX_PROJECT_NAME:-egx-$host}
else
    target=${address%%:*}
    dir=${EGX_DIR:-/opt/egx-genesis}
    project=${EGX_PROJECT_NAME:-egx-genesis}
    EGX_SSH_USER=${EGX_SSH_USER:-deploy}
fi
env_file=${EGX_ENV_DIR:+$EGX_ENV_DIR/$host.env}
env_file=${env_file:-${EGX_ENV_FILE:-$dir/deploy/.env}}

if [[ -n ${EGX_PULL:-} ]]; then pull=$EGX_PULL
elif [[ -n ${EGX_REGISTRY:-} ]]; then pull=1
else pull=0; fi

if [[ ${EGX_LB_TRANSPORT:-$transport} == local ]]; then
    lb_target=local
else
    lb_target=${EGX_LB_ADDRESS:?EGX_LB_ADDRESS is required when the load balancer is reached over ssh}
fi
lb_container=${EGX_LB_CONTAINER:-egx-lb}
lb_socket=${EGX_SOCKET:-/tmp/egx-haproxy-admin.sock}
drain_timeout=${EGX_DRAIN_TIMEOUT:-30}
health_timeout=${EGX_HEALTH_TIMEOUT:-120}
ready_timeout=${EGX_READY_TIMEOUT:-60}

log() { printf '[%s] %s\n' "$(date -u +%H:%M:%SZ)" "$*"; }

# Run a command on the target host. ssh joins the arguments, so callers keep them quote-free.
run_on() {
    local on=$1
    shift
    if [[ $on == local ]]; then "$@"; else ssh -o BatchMode=yes "$EGX_SSH_USER@$on" "$@"; fi
}

compose() {
    run_on "$target" docker compose --project-name "$project" --env-file "$env_file" \
        -f "$dir/deploy/compose.yml" "$@"
}

lb_admin() {
    # A failing command is reported by the wait that follows it, not by aborting mid-deploy.
    printf '%s\n' "$1" |
        run_on "$lb_target" docker exec -i "$lb_container" socat -T1 stdio "UNIX-CONNECT:$lb_socket" || true
}

# "<backend>/<server> <status> <sessions>" for every server this host has in the load balancer.
lb_servers() {
    lb_admin "show stat" | awk -F, -v host="$host" -f "$repo/deploy/lb/stat.awk"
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

# Drained: the load balancer sends no new request to this host.
status_is_drain() {
    local rows
    rows=$(lb_servers)
    [[ -n $rows ]] && awk '$2 != "DRAIN" { exit 1 }' <<< "$rows"
}

# No session left, so nothing is in flight when the containers are replaced.
no_sessions() {
    local rows
    rows=$(lb_servers)
    [[ -n $rows ]] && awk '$3 != "0" { exit 1 }' <<< "$rows"
}

# Every service that has a health check answers it. Compose already waited for this, so a
# failure here means a container went unhealthy again after it first came up.
healthy() {
    local rows
    rows=$(compose ps --format '{{.Service}}:{{.Health}}')
    for service in api runtime studio; do
        grep -q "^$service:" <<< "$rows" || continue # not part of this deployment
        grep -q "^$service:healthy$" <<< "$rows" || return 1
    done
}

# The load balancer's own checks pass, so the host is taking traffic again.
in_service() {
    local rows
    rows=$(lb_servers)
    [[ -n $rows ]] || return 1
    awk '$2 != "UP" { exit 1 }' <<< "$rows"
}

drained_host=0
trap 'if (( drained_host )); then log "$host stays out of service until a deploy succeeds"; fi' EXIT

servers=$(lb_servers | awk '{ print $1 }')
if [[ -z $servers ]]; then
    log "the load balancer has no server named $host"
    exit 1
fi

log "draining $host from the load balancer: $servers"
for server in $servers; do
    lb_admin "set server $server state drain" > /dev/null
done
drained_host=1
# Stopping new traffic is not negotiable; waiting for the last session is bounded, because an
# idle keep-alive connection can outlive the wait and the stop grace period covers it anyway.
wait_for "$host to be drained" "$drain_timeout" status_is_drain
if ! wait_for "$host to finish in-flight requests" "$drain_timeout" no_sessions; then
    log "continuing with sessions still open on $host"
fi

log "deploying $host"
if (( pull )); then compose pull; fi
compose up -d --remove-orphans --wait --wait-timeout "$health_timeout"

log "health-checking $host"
wait_for "$host to report healthy" "$health_timeout" healthy

log "returning $host to service"
for server in $servers; do
    lb_admin "set server $server state ready" > /dev/null
done
wait_for "$host to pass the load balancer health checks" "$ready_timeout" in_service

drained_host=0
log "$host is deployed and in service"
