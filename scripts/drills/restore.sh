#!/usr/bin/env bash
# Restore drill: proves point-in-time recovery within RPO 15 minutes and RTO 4 hours (ADR-0033,
# issue #228). The passphrase comes from EGX_BACKUP_CIPHER_KEY_FILE (default
# /run/secrets/egx_backup_cipher_key) and is never printed.
#
#   restore.sh --check
#   restore.sh --score --rpo-minutes <n> --rto-minutes <n>
#   restore.sh --restore --scratch <container> [--target-time <iso>]
#
# --restore only ever writes to the scratch container, which mounts the repository read-only.
set -euo pipefail

stanza=egx
rpo_limit=15
rto_limit=240
key_file=${EGX_BACKUP_CIPHER_KEY_FILE:-/run/secrets/egx_backup_cipher_key}
config=${PGBACKREST_CONFIG:-/etc/pgbackrest/pgbackrest.conf}
pgdata=/var/lib/postgresql/19/docker
mode=
scratch=
target_time=
rpo=
rto=

usage() {
  sed -n '2,10p' "$0" >&2
  exit 2
}

while (( $# )); do
  case $1 in
    --check|--restore|--score) mode=${1#--}; shift ;;
    --scratch) scratch=${2:-}; shift 2 ;;
    --target-time) target_time=${2:-}; shift 2 ;;
    --rpo-minutes) rpo=${2:-}; shift 2 ;;
    --rto-minutes) rto=${2:-}; shift 2 ;;
    *) usage ;;
  esac
done
[[ -n $mode ]] || usage

to_epoch() {
  # GNU and busybox both parse "YYYY-MM-DD hh:mm:ss" with -u, but not the ISO T and Z.
  local value=${1%Z}
  date -u -d "${value/T/ }" +%s
}

need_key() {
  if [[ ! -r $key_file ]] || [[ ! -s $key_file ]]; then
    echo "backup_cipher_key_missing: $key_file is missing or unreadable" >&2
    exit 1
  fi
  # Exported, never an argument: argv is readable by every local user, the environment is not.
  PGBACKREST_REPO1_CIPHER_PASS=$(<"$key_file")
  PGBACKREST_REPO2_CIPHER_PASS=$PGBACKREST_REPO1_CIPHER_PASS
  export PGBACKREST_REPO1_CIPHER_PASS PGBACKREST_REPO2_CIPHER_PASS
}

score() {
  if [[ ! $rpo =~ ^[0-9]+$ ]] || [[ ! $rto =~ ^[0-9]+$ ]]; then usage; fi
  printf 'rpo_minutes=%s rto_minutes=%s\n' "$rpo" "$rto"
  status=0
  if (( rpo > rpo_limit )); then
    echo "rpo_exceeded: rpo_minutes=$rpo above $rpo_limit" >&2
    status=1
  fi
  if (( rto > rto_limit )); then
    echo "rto_exceeded: rto_minutes=$rto above $rto_limit" >&2
    status=1
  fi
  exit "$status"
}

exec_scratch() {  # exec_scratch <user> <docker exec flags...> <command...>
  # -e without a value forwards the variable from this shell's environment.
  docker exec -u "$1" -e PGBACKREST_REPO1_CIPHER_PASS -e PGBACKREST_REPO2_CIPHER_PASS "${@:2}"
}

case $mode in
  score)
    score
    ;;
  check)
    need_key
    if [[ ! -r $config ]]; then
      echo "pgbackrest_config_missing: $config is not readable" >&2
      exit 1
    fi
    pgbackrest --config="$config" --stanza=$stanza check
    echo "backup_repository_ok: stanza $stanza checked, encrypted with aes-256-cbc"
    ;;
  restore)
    need_key
    [[ -n $scratch ]] || usage
    # --target-time is the RPO baseline: the point the drill promised the data would be at.
    # The restore itself targets the latest recoverable point, because a target after the end of
    # the archive makes PostgreSQL abort recovery ("ended before the recovery target").
    target_time=${target_time:-$(date -u +'%Y-%m-%d %H:%M:%S+00')}
    started=$(date +%s)
    exec_scratch postgres "$scratch" pgbackrest --stanza=$stanza restore
    # --target-time is not given to pgBackRest: without a recovery target PostgreSQL replays the
    # whole archive, which is the latest recoverable point. A target after the end of the archive
    # would abort recovery with "ended before the recovery target".
    exec_scratch postgres "$scratch" touch "$pgdata/recovery.signal"
    # Recovery replays archived WAL through archive-get, which needs the passphrase as well.
    exec_scratch postgres -d "$scratch" postgres -D "$pgdata" \
      -c config_file=/etc/egx/postgresql.conf -c archive_mode=off
    # pg_isready alone answers during recovery, before the archived WAL is replayed: wait for
    # the promoted node, which is also when an operator could serve traffic from it.
    ready() {
      docker exec "$scratch" pg_isready -h 127.0.0.1 -U egx -d egx_genesis >/dev/null 2>&1 &&
        [[ $(docker exec -u postgres "$scratch" psql -U egx -d egx_genesis -tAc \
          'select not pg_is_in_recovery()' 2>/dev/null) == t ]]
    }
    deadline=$(( started + rto_limit * 60 ))
    until ready; do
      if (( $(date +%s) >= deadline )); then
        echo "rto_exceeded: the restored node was not ready after $rto_limit minutes" >&2
        exit 1
      fi
      sleep 2
    done
    rto=$(( ($(date +%s) - started + 59) / 60 ))
    replay=$(docker exec -u postgres "$scratch" psql -U egx -d egx_genesis -tAc \
      'select coalesce(extract(epoch from pg_last_xact_replay_timestamp()), 0)::bigint')
    if (( replay == 0 )); then
      echo "replay_timestamp_missing: the restored node replayed no WAL" >&2
      exit 1
    fi
    rpo=$(( ( $(to_epoch "$target_time") - replay + 59 ) / 60 ))
    (( rpo > 0 )) || rpo=0
    score
    ;;
esac
