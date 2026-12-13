#!/usr/bin/env bash
# Backup age alarm (issue #228): the newest backup must be under 15 minutes old, or RPO 15 min
# (ADR-0033) is already broken. Prints backup_age_seconds=<n> and exits 1 with
# backup_age_exceeded above 900 seconds.
#
#   backup-age.sh [--now <iso>] [--last-archive <iso>]
#
# Without --last-archive the last archived WAL time is read from pg_stat_archiver: RPO is bounded
# by WAL archiving (archive_timeout=60), not by the 4-hourly backups. The two options exist so the
# test needs no database.
set -euo pipefail

limit=900
now=
last=

while (( $# )); do
  case $1 in
    --now) now=${2:-}; shift 2 ;;
    --last-archive) last=${2:-}; shift 2 ;;
    *) echo "usage: backup-age.sh [--now <iso>] [--last-archive <iso>]" >&2; exit 2 ;;
  esac
done

[[ -n $now ]] || now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
if [[ -n $last ]]; then
  # Strip the ISO form down to what both GNU and busybox date parse.
  value=${last%Z}
  last_epoch=$(date -u -d "${value/T/ }" +%s)
else
  last_epoch=$(psql -U egx -d egx_genesis -tAc "select coalesce(extract(epoch from last_archived_time), 0)::bigint from pg_stat_archiver")
  if (( last_epoch == 0 )); then
    echo "archive_missing: no WAL has been archived" >&2
    exit 1
  fi
fi

value=${now%Z}
age=$(( $(date -u -d "${value/T/ }" +%s) - last_epoch ))
printf 'backup_age_seconds=%s\n' "$age"
if (( age > limit )); then
  echo "backup_age_exceeded: newest backup is ${age}s old, limit ${limit}s" >&2
  exit 1
fi
