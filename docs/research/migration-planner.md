# P7 result: migration planner on a 1-million-row Managed Table

Result of spec §7 gate **P7** (ADR-0009, ADR-0018), implemented for issue #48. **Verdict: PASS.**
The hand-rolled planner approach from `schema-migrations.md` §1 works on a real 1-million-row
table under load: allowlisted changes never block users, the Record Store → Managed Table
switch runs online, and everything outside the allowlist is refused at plan time. No narrowing
of the ADR-0018 allowlist was needed.

The proof lives in `src/EgxGenesis.Api.Tests/Spikes/MigrationPlanner.cs` +
`MigrationPlannerTests.cs` and runs against the real PostgreSQL from `compose.yml` on every
`scripts/test.sh` (CI included). It uses its own `app_migrate` schema and `egx_p7_*` roles so
it never interferes with the P6 RLS fixture.

## 1. What was built

- `MigrationPlanner`: the planner skeleton. Each ADR-0018-allowed change maps to one
  pre-reviewed DDL template (`PlanStep` with its transactionality). Every transactional step
  runs with `SET LOCAL lock_timeout = '2s'` and fails fast; the single step PostgreSQL forbids
  in a transaction (`CREATE INDEX CONCURRENTLY`) runs as a non-transactional step with a
  session-scoped timeout. Anything outside the allowlist throws `AllowlistViolationException`
  before any SQL exists — a destructive or table-rewriting change cannot reach the database
  silently.
- `MigrationRunner`: executes plan steps with the lock-timeout preamble.
- The switch test follows the expand → backfill → cut over sequence from
  `schema-migrations.md` §6, including `ON CONFLICT (id) DO NOTHING` keyed batches (idempotent
  by construction) and verification across both stores: row counts, `sum(amount_egp)`, and a
  per-row value comparison (`IS DISTINCT FROM`, which catches swapped or missing values that a
  global sum would miss).

## 2. Acceptance criteria → evidence

| AC (issue #48) | Test |
|---|---|
| Allowed changes run with a lock timeout and never block users | `AllowedChanges_FailFastOnLockTimeout_NeverRewriteOrBlockUsers` — (a) DDL behind a held row lock aborts with `55P03` (lock_not_available) after ~2 s instead of queueing; (b) `ADD COLUMN … NOT NULL DEFAULT <constant>` on 1M rows leaves `pg_class.relfilenode` unchanged (metadata-only, no rewrite) and instantly reads back the default; (c) user INSERT/SELECT keep completing with normal latency throughout a `CREATE INDEX CONCURRENTLY` build on 1M rows, and the index finishes VALID |
| Constraints added NOT VALID then validated; indexes built concurrently | `Constraints_AddedNotValid_SkipExistingRows_ThenValidated` — `CHECK … NOT VALID` is added over a violating existing row (proof the add does not scan), new violating rows are rejected (`23514`), `VALIDATE CONSTRAINT` fails while the bad row exists and passes after cleanup with `pg_constraint.convalidated = true`. The concurrent index build is in the AC-1 test |
| Online Record Store → Managed Table switch keeps pinned readers working | `RecordStoreToManagedTableSwitch_KeepsPinnedReadersWorking` — 1M JSONB rows backfilled into the generated table in 20 keyed idempotent batches; counts and `sum(amount_egp)` match exactly; cut-over flips the Entity's current Storage Mode; runtime writes to the Record Store are then rejected (`42501`, read-only) while a `REPEATABLE READ` snapshot opened before the switch still reads its row afterwards |
| Failure: narrow the allowlist | `UnsafeChanges_ThrowAllowlistViolation_AtPlanTime` — narrowing `varchar(100)` and (by the same rule) `int` → `bigint` throw at plan time with the expand-and-contract instruction; allowed widenings and `DROP NOT NULL` still apply. The allowlist held, so no narrowing was needed |

## 3. Findings that change the design notes

1. **`SET LOCAL lock_timeout` does fail fast, measurably.** The blocked `ALTER TABLE` in AC-1(a)
   aborts with `55P03` after the timeout while a user transaction holds a row lock — the exact
   stall scenario R3 warns about is now proven preventable in the spike.
2. **Metadata-only changes are provable without timing.** Comparing `pg_class.relfilenode`
   before/after an `ADD COLUMN … NOT NULL DEFAULT` is a deterministic no-rewrite proof on
   PostgreSQL 11+; prefer it over elapsed-time assertions in future gates.
3. **`NOT VALID` behaviour confirmed.** A `CHECK … NOT VALID` is enforced for new rows but not
   for existing ones — so the add succeeds over violations, and `VALIDATE` is the enforcement
   point. This is the R2 recipe working exactly as documented.
4. **Npgsql practicalities for the Phase 5 runner.** A single `NpgsqlCommand` cannot carry
   multiple SQL commands when it has parameters (extended protocol), and a data reader must be
   fully consumed and closed before the next command or `COMMIT` on the same connection. The
   runner in Phase 5 should execute one statement per command.

## 4. Still open (unchanged by this spike)

- Dual-write window and concurrency-token carry-over (`schema-migrations.md` §6) — the spike
  backfills from a quiet table; production needs the dual-write phase designed and tested.
- Quarantine of records that fail type conversion during backfill (§6 step 4) — not exercised.
- The journal/resume mechanism (§3 rule 6) and drift check (R10) are Phase 5 build work.
- INVALID-index cleanup on failed `CREATE INDEX CONCURRENTLY` (R4) is designed but not
  exercised here.
