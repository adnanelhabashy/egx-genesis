# Restoring PostgreSQL from backup

Point-in-time recovery of the platform database (ADR-0033, ADR-0044, issue #228). Targets:
**RPO 15 minutes**, **RTO 4 hours**. The repository is encrypted with aes-256-cbc and the
passphrase lives in OpenBao, never in this repository (ADR-0039).

| What | Where |
|---|---|
| Primary | `deploy/postgres/compose.yml`, data in the `postgres-data` volume |
| Repository 1 | volume `pgbackrest-repo`, path `/var/lib/pgbackrest` |
| Repository 2 (offsite, ADR-0033) | `/mnt/backup-offsite/pgbackrest`, on the second location's storage |
| Configuration | `deploy/postgres/pgbackrest.conf`, `deploy/postgres/postgresql.conf` |
| Schedule | `deploy/postgres/pgbackrest-schedule.cron` (full Sunday, differential Mon–Sat, incremental every 4 hours, WAL continuously) |
| Drill | `scripts/drills/restore.sh`, nightly job `Restore_drill_meets_targets` in `.github/workflows/nightly-drills.yml` |
| Backup alarm | `scripts/backup/backup-age.sh` |

## The key

The cipher passphrase is one secret, in OpenBao, mounted read-only at
`/run/secrets/egx_backup_cipher_key` (override with `EGX_BACKUP_CIPHER_KEY_FILE`). The mounted file must be readable by the
container's `postgres` user (uid 70 in the Alpine image): `archive_command` reads it on every WAL
segment, and an unreadable key stops archiving. Every pgBackRest
caller — `archive_command`, the cron schedule, `restore.sh` — exports
`PGBACKREST_REPO1_CIPHER_PASS` and `PGBACKREST_REPO2_CIPHER_PASS` from that file. Without it a
backup, a `check` or a restore fails with `backup_cipher_key_missing`; nothing can read an
encrypted repository. Keep a second copy of the key in the same escrow as the OpenBao unseal
keys: losing it loses every backup.

## First run, before the schedule starts

A differential or incremental backup and `pgbackrest check` need a full backup as their parent.

```bash
export PGBACKREST_REPO1_CIPHER_PASS="$(cat /run/secrets/egx_backup_cipher_key)"
export PGBACKREST_REPO2_CIPHER_PASS="$PGBACKREST_REPO1_CIPHER_PASS"
docker compose -p egx-postgres -f deploy/postgres/compose.yml exec -T postgres \
  pgbackrest --stanza=egx stanza-create
docker compose -p egx-postgres -f deploy/postgres/compose.yml exec -T postgres \
  pgbackrest --stanza=egx --type=full backup
```

Install `deploy/postgres/pgbackrest-schedule.cron` as the `postgres` user's crontab afterwards.
`scripts/drills/restore.sh --check` proves the stanza, the WAL archive and both repositories
without restoring anything.

## The nightly drill

```bash
scripts/drills/restore.sh --check                            # key, config and pgbackrest check
scripts/drills/restore.sh --restore --scratch <container>    # restore, measure, score
scripts/drills/restore.sh --score --rpo-minutes 15 --rto-minutes 240
```

`--restore` restores the latest recoverable point into the scratch node (`egx-restore-drill`),
starts it, waits for `pg_isready`, and computes:

- **RPO** as `--target-time` (default the drill start) minus the restored node's
  `pg_last_xact_replay_timestamp()`: how much committed data the backups could not deliver.
- **RTO** as the wall time from the restore command to `pg_isready`.

It prints `rpo_minutes=<n> rto_minutes=<n>` and exits 1 on `rpo_exceeded` above 15 minutes or
`rto_exceeded` above 240. It never writes to the primary; the scratch node mounts the repository
read-only and uses the throwaway `drill-data` volume. Remove that volume between drills
(`docker compose -p egx-postgres -f deploy/postgres/compose.yml rm -sfv egx-restore-drill` plus
`docker volume rm`), because pgBackRest refuses to restore into a non-empty data directory.

The nightly workflow builds the image, starts a throwaway primary and repository of its own with
a key generated into a temporary directory, takes a full backup, writes a row, and runs the same
drill. It proves the mechanics; the quarterly drill on the production repository is the one that
proves the operators and the offsite copy.

## A real restore

1. Declare the incident and record an audited Outage Notice if deadlines are affected (ADR-0033).
2. Stop the API and worker hosts so nothing writes: `scripts/deploy.sh` drains them first.
3. On a fresh database host, restore into an empty data directory with the same command
   `restore.sh --restore` uses, with `--target` the last good time. Restoring into a scratch node
   first and running the verification below is preferred; it also measures the RTO.
4. Start PostgreSQL with the deployed configuration (`config_file=/etc/egx/postgresql.conf`).
5. Verify: `pg_isready`, `select pg_is_in_recovery()`, row counts of the module schemas, the audit
   chain verifier, then the API health check on one host.
6. Point the application hosts at the restored database, deploy, and confirm sign-in and one
   Business Record write. Record the achieved RPO and RTO in the incident.

## The second backup tool

pgBackRest 2.60.1 is MIT and its maintainer funding is a watch item (ADR-0046, audit §7). The
free alternative was evaluated before PITR is relied on (ADR-0050):

| Tool | Licence | PITR | Encryption at rest | Offline | Verdict |
|---|---|---|---|---|---|
| Second backup tool | WAL-G (latest 3.x), Apache-2.0 | yes, continuous WAL shipping | yes, libsodium AES-256 | yes, filesystem or S3 | accepted as the documented fallback; not yet drilled |

PITR relies on pgBackRest 2.60.1 today. Moving to WAL-G means a new repository, a new key and a
passing restore drill before the old repository is retired; the runbook above then points at it.

## Alarms

| Signal | Meaning | Action |
|---|---|---|
| `backup_age_seconds` above 900 (`backup_age_exceeded`) | no WAL was archived in 15 minutes (`pg_stat_archiver.last_archived_time`): RPO is already broken | check `archive-push` errors in the PostgreSQL log, `pgbackrest info`, disk space on both repositories, and the key mount |
| `archive-push` failures in `postgresql.conf` logs | WAL is not reaching the repository | fix archiving before the next failure; the primary keeps WAL until `pg_wal` fills |
| `restore.sh --check` fails | the stanza, archive or a repository is unusable | drill the surviving repository and open an incident on the other |
