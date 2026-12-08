# P6 result: RLS isolation between Applications

Result of spec §7 gate **P6** (ADR-0005), implemented for issue #42. **Verdict: PASS — not a
blocker.** The isolation model holds on PostgreSQL 19 exactly as ADR-0005 describes, provided the
three corrections in §3 below are baked into the Phase 1 schema work.

The proof lived in `src/EgxGenesis.Api.Tests/RlsIsolationTests.cs` +
`RlsFixture.cs`; issue #56 replaced them with the production suite
(`SharedTableIsolationTests.cs`, `TaskInboxPolicyTests.cs`, `ApplicationScope` in
`src/EgxGenesis.Persistence`), which runs against the real PostgreSQL from
`compose.yml` on every `scripts/test.sh` (CI included). The test names below are the
spike's historical record.

## 1. What was built

The fixture creates the ADR-0005 role split from nothing, then the tests act only through the
runtime role:

- `egx_migrator` (NOLOGIN) owns everything: the `platform` schema with a shared `records`
  table (Record Store stand-in, carries `application_id`), and the per-Application Managed
  Table schemas `app_a.purchase_request` / `app_b.purchase_request`.
- `egx_runtime` (LOGIN, `NOBYPASSRLS`) owns nothing. Every call runs inside a transaction that
  first executes `set_config('app.application_id', $1, true)` — the transactional `SET LOCAL`
  wrapper that makes the pattern safe with connection pooling.
- Every table has `ENABLE ROW LEVEL SECURITY`, `FORCE ROW LEVEL SECURITY`, and one deny-when-missing
  policy on both `USING` and `WITH CHECK`:
  `application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid`.

## 2. Acceptance criteria → evidence

| AC (issue #42) | Test |
|---|---|
| Cross-Application reads return nothing on shared tables, forgotten filter | `ForgottenFilter_CrossApplicationRead_ReturnsNothing` — unfiltered `SELECT` under Application A sees only A's row |
| Cross-Application writes change nothing | `ForgottenFilter_CrossApplicationWrite_ChangesNothing` — unfiltered `UPDATE`/`DELETE` under A affect 0 rows; `CrossApplicationInsert_IsRejected` — an INSERT carrying B's `application_id` fails with 42501 |
| Same for a per-Application schema, including a wrong-schema query | `ManagedTable_WrongSchemaQuery_ReturnsNothing` — querying `app_a.purchase_request` while running as B returns nothing; `ManagedTable_CrossApplicationWrite_IsRejected` |
| Missing Application setting denies everything | `MissingApplicationSetting_DeniesEverything` — with no `SET LOCAL`, reads return nothing, `UPDATE`/`DELETE` affect 0 rows, INSERT fails |
| — | `SetLocal_LeavesEmptyStringResidue_AfterCommit` — reproduces the `''`-not-NULL residue on a pooled session that makes the plain `::uuid` cast throw (§3.1) |
| Runtime role has no BYPASSRLS and owns no tables | `RuntimeRole_HasNoBypassRls_AndOwnsNothing` — asserts `pg_roles.rolbypassrls = false`, zero owned tables, schemas owned by `egx_migrator` |
| FORCE RLS | `ForceRowSecurity_IsEnabledOnEveryTable` — `pg_class.relforcerowsecurity` on all three tables |

All 8 tests pass from a fresh `docker compose down -v` cycle, twice in a row (the fixture is
re-runnable).

## 3. Findings that change the design notes

1. **`SET LOCAL` leaves an empty-string residue on pooled sessions.** After a transaction that
   set `app.application_id` commits, `current_setting('app.application_id', true)` on the reused
   session returns `''`, not NULL (reproduced by `SetLocal_LeavesEmptyStringResidue_AfterCommit`).
   The policy expression then throws `22P02` (invalid uuid) on the next unscoped query — still
   fail-closed, but an error rather than "returns nothing".
   Fix: wrap with `NULLIF(..., '')` (done in the tests; `research/schema-migrations.md` §5 has
   been corrected). This applies to *every* policy written for the platform.
2. **PG 15+ withholds the `public` schema from non-owners.** The migration role cannot create
   platform tables in `public`. The tests use a dedicated `platform` schema — Phase 1's planned
   per-module schemas (spec §6) are the production answer; do not put platform tables in `public`.
3. **`CREATE SCHEMA` needs database-level `CREATE`, and database-level grants block `DROP ROLE`.**
   The migration role needs `GRANT CREATE ON DATABASE` (runtime gets only `CONNECT`). Note for
   migrator lifecycle tooling: a database-level ACL grant must be revoked before the role can be
   dropped.

## 4. Still open (unchanged by this spike)

- R8 covert channel (FK/unique checks bypass RLS) — keep `application_id` in every cross-table key.
- Startup self-check querying `pg_roles`/`pg_class` (research doc R6) ships with Phase 1.
- PgBouncer transaction pooling with `SET LOCAL` remains "expected safe, inferred" — retest when
  ADR-0044's pooling layer lands.
