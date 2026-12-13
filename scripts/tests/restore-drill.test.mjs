// The restore drill and encrypted backups of issue #228.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const script = fileURLToPath(new URL("../drills/restore.sh", import.meta.url));
const backupAge = fileURLToPath(new URL("../backup/backup-age.sh", import.meta.url));
const read = (path) => readFileSync(new URL(path, import.meta.url), "utf8");

test("Restore_requires_key", () => {
  const env = { ...process.env, EGX_BACKUP_CIPHER_KEY_FILE: "/nonexistent/egx_backup_cipher_key" };
  delete env.PGBACKREST_REPO1_CIPHER_PASS;
  const result = spawnSync("bash", [script, "--check"], { encoding: "utf8", env });
  assert.equal(result.status, 1);
  assert.match(result.stderr, /backup_cipher_key_missing/);
});

test("Pgbackrest_config_encrypts", () => {
  const config = read("../../deploy/postgres/pgbackrest.conf");
  assert.match(config, /^repo1-cipher-type=aes-256-cbc$/m);
  assert.match(config, /^repo1-retention-full=4$/m);
  assert.match(config, /^repo1-retention-diff=14$/m);
  // The passphrase comes from the key file, never from the configuration.
  assert.doesNotMatch(config, /^\s*repo1-cipher-pass\s*=/m);
  // ADR-0033: the second location is a repository too, encrypted the same way.
  assert.match(config, /^repo2-path=\/mnt\/backup-offsite\/pgbackrest$/m);
  assert.match(config, /^repo2-cipher-type=aes-256-cbc$/m);
});

test("Wal_archiving_configured", () => {
  const postgres = read("../../deploy/postgres/postgresql.conf");
  const cron = read("../../deploy/postgres/pgbackrest-schedule.cron");
  assert.match(postgres, /^archive_mode\s*=\s*on$/m);
  assert.match(postgres, /^archive_command\s*=\s*'[^']*pgbackrest --stanza=egx archive-push %p[^']*'$/m);
  assert.match(postgres, /^archive_timeout\s*=\s*60$/m);
  for (const type of ["full", "diff", "incr"]) {
    assert.match(cron, new RegExp(`--type=${type} backup$`, "m"), `schedule has no --type=${type} line`);
  }
});

test("Backup_age_alert", () => {
  const result = spawnSync("bash",
    [backupAge, "--now", "2026-12-11T10:16:00Z", "--last-archive", "2026-12-11T10:00:00Z"],
    { encoding: "utf8" });
  assert.equal(result.status, 1);
  assert.match(result.stdout, /backup_age_seconds=960/);
  assert.match(result.stderr, /backup_age_exceeded/);

  const fresh = spawnSync("bash",
    [backupAge, "--now", "2026-12-11T10:10:00Z", "--last-archive", "2026-12-11T10:00:00Z"],
    { encoding: "utf8" });
  assert.equal(fresh.status, 0, fresh.stderr);
  assert.match(fresh.stdout, /backup_age_seconds=600/);
});

test("Restore_rejects_slow_drill", () => {
  // --score needs neither the key nor a repository.
  const env = { ...process.env, EGX_BACKUP_CIPHER_KEY_FILE: "/nonexistent/egx_backup_cipher_key" };
  const slow = spawnSync("bash", [script, "--score", "--rpo-minutes", "16", "--rto-minutes", "240"],
    { encoding: "utf8", env });
  assert.equal(slow.status, 1);
  assert.match(slow.stderr, /rpo_exceeded/);

  const slowRto = spawnSync("bash", [script, "--score", "--rpo-minutes", "15", "--rto-minutes", "241"],
    { encoding: "utf8", env });
  assert.equal(slowRto.status, 1);
  assert.match(slowRto.stderr, /rto_exceeded/);

  const within = spawnSync("bash", [script, "--score", "--rpo-minutes", "15", "--rto-minutes", "240"],
    { encoding: "utf8", env });
  assert.equal(within.status, 0, within.stderr);
  assert.match(within.stdout, /rpo_minutes=15 rto_minutes=240/);
});

test("Runbook_records_second_tool", () => {
  const runbook = read("../../docs/runbooks/restore.md");
  const rows = runbook.split("\n").filter((line) => line.startsWith("| Second backup tool |"));
  assert.equal(rows.length, 1, "docs/runbooks/restore.md needs exactly one | Second backup tool | row");
  assert.match(rows[0], /WAL-G/);
  assert.match(rows[0], /Apache-2\.0/);
  assert.match(rows[0], /fallback/i);
  assert.match(runbook, /PITR relies on pgBackRest/);
});
