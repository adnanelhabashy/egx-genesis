#!/usr/bin/env bash
# Backup age alarm (issue #228): the newest backup must be under 15 minutes old, or RPO 15 min
# (ADR-0033) is already broken. Prints backup_age_seconds=<n> and exits 1 with
# backup_age_exceeded above 900 seconds.
#
#   backup-age.sh [--now <iso>] [--last-archive <iso>]
#
# Without --last-archive the newest backup stop is read from `pgbackrest info --output=json`.
# The two options exist so the test needs no repository.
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
  last_epoch=$(pgbackrest --stanza=egx info --output=json | perl -MJSON::PP -0777 -ne '
    my ($stanza) = grep { $_->{name} eq "egx" } @{ decode_json($_) };
    my @stop = sort { $a <=> $b } map { $_->{timestamp}{stop} } @{ $stanza->{backup} // [] };
    die "backup_missing: stanza egx has no backup\n" unless @stop;
    print $stop[-1], "\n";')
fi

value=${now%Z}
age=$(( $(date -u -d "${value/T/ }" +%s) - last_epoch ))
printf 'backup_age_seconds=%s\n' "$age"
if (( age > limit )); then
  echo "backup_age_exceeded: newest backup is ${age}s old, limit ${limit}s" >&2
  exit 1
fi
