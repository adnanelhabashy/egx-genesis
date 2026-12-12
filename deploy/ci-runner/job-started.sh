#!/usr/bin/env bash
# Runs before every job on a local runner (ACTIONS_RUNNER_HOOK_JOB_STARTED). It empties this
# runner's own Docker engine, so no container, volume or database from an earlier job survives.
# Images stay, to keep later pulls fast.
set -euo pipefail
containers=$(docker ps -aq)
[[ -z "$containers" ]] || docker rm -f $containers > /dev/null
docker volume prune -af > /dev/null
docker network prune -f > /dev/null
