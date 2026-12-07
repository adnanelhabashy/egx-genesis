# Runtime schema generation and safe PostgreSQL migrations

Research for issue #8. Fact sheet and risk list for the Data Model engine's **Managed Table** Storage Mode (ADR-0009), additive-only changes (ADR-0018) and Application isolation (ADR-0005).

Sources were read on 2026-12-06. PostgreSQL docs quoted are the "current" pages, which were **PostgreSQL 19** at the time; version-specific features are labelled. Items marked **(unverified)** come from general knowledge and were not confirmed against a primary source in this pass.

## 1. Summary

- No off-the-shelf .NET library turns a *runtime* metadata model into reviewed, online-safe PostgreSQL DDL. The script runners (DbUp, FluentMigrator, sqitch, Liquibase) apply changes someone has already written. They do not diff a model. EF Core can diff two models in code, but the API is low-level and tied to EF's model types.
- **Recommendation: hand-roll a small, typed "Data Model Version N → N+1" planner.** ADR-0018 allows only a few kinds of change (add a field, relax a field, widen a type, retire a field), so the planner stays small. Each operation maps to a fixed, pre-reviewed DDL template with a known lock level. That gives the diff, the dry-run plan and the Reviewer view in one place. Keep a tracking table (DbUp-style journal) of what has been applied.
- Atlas Community (Apache-2.0) can diff tables, columns, indexes and foreign keys in PostgreSQL. RLS policies, views, functions and triggers need Atlas Pro, which is a paid, proprietary build. Liquibase 5.0+ is FSL, not OSI open source. Neither is needed if the planner is hand-rolled.
- Online safety comes down to five rules: set `lock_timeout` on every DDL step; add columns as nullable or with constant defaults; add constraints `NOT VALID` and validate them separately; build indexes with `CONCURRENTLY` outside a transaction; never rewrite a table in place.
- RLS with `SET LOCAL` works with connection pooling only if every runtime command runs inside an explicit transaction, and only if the runtime role neither owns the tables nor has `BYPASSRLS`.
- The Record Store → Managed Table switch is an **expand → backfill → cut over** data migration. The generated table must hold the union of all Data Model Versions' fields, Retired ones included. Read and write routing must follow the Entity's *current* Storage Mode, not the Storage Mode in force when a pinned Release was built.

## 2. Tooling options for generating and diffing DDL in .NET

| Option | License | What it is | Diff from a model? | Fit |
|---|---|---|---|---|
| Hand-rolled planner | n/a | Our code emits DDL from typed operations | Yes: we diff Data Model Versions, not database catalogs | **Best fit.** The change set is small and closed (ADR-0018). |
| DbUp | MIT ([repo](https://github.com/DbUp/DbUp)) | Runs SQL scripts and records applied ones in a journal table; `dbup-postgresql` package | No | Useful as a runner/journal pattern for platform migrations; we could copy the idea in a few lines rather than adopt it for generated DDL |
| FluentMigrator | Apache-2.0 ([repo](https://github.com/fluentmigrator/fluentmigrator)), v7.1.0 supports .NET 9 | C# migration classes, versioned, with a provider-neutral expression model | No | Compiled migration classes don't suit runtime metadata. A preview-only mode exists **(unverified)**. |
| EF Core runtime model | MIT | `IMigrationsModelDiffer.GetDifferences(IRelationalModel, IRelationalModel)` produces `MigrationOperation`s; `IMigrationsSqlGenerator` turns them into SQL ([API](https://learn.microsoft.com/en-us/dotnet/api/microsoft.entityframeworkcore.migrations.imigrationsmodeldiffer), [custom operations](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/operations)) | Yes, between two EF models | Feasible but awkward. We would have to build an EF `IModel` per Data Model Version. A model is cached per context type unless `IModelCacheKeyFactory` is replaced ([docs](https://learn.microsoft.com/en-us/ef/core/modeling/dynamic-model)). The generated SQL is not online-safe (no `CONCURRENTLY`, no `NOT VALID`, no `lock_timeout`), so we would post-process it anyway. |
| Atlas | Community build: Apache-2.0. Standard binary: "Atlas MSA" with proprietary features ([community edition](https://atlasgo.io/community-edition), [features](https://atlasgo.io/features)) | Go CLI; declarative schema diff and versioned migrations | Yes. Declarative migrations and schema diffing are "Open" for PostgreSQL | RLS/policies, views, functions, triggers, sequences, extensions, partitioning, lint, approval policies and drift detection are **Pro-only**. Pro is $9/seat/month on the features page. Shelling out to a Go binary from .NET adds an external process to ship offline. |
| Liquibase | **FSL-1.1-ALv2 from v5.0** (Sept 2025); each release becomes Apache-2.0 two years after it ships; "competing use" such as offering it as a managed service is restricted ([announcement](https://www.liquibase.com/blog/liquibase-community-for-the-future-fsl)) | Java changelog runner | Diff exists but is changelog-oriented | Needs a JVM on-prem, and FSL needs a legal review. No advantage for our closed change set. |
| sqitch | MIT ([repo](https://github.com/sqitchers/sqitch)) | Perl; plan file plus native SQL change scripts; PostgreSQL 8.4–18 tested | No | Perl runtime; script-based. Not a fit for generated DDL. |

**Why hand-rolled fits.** ADR-0018 limits a published Version to adding or relaxing. The planner therefore has about six operation kinds: create Entity table, add column, drop NOT NULL, widen type, add index, add FK. A Retired field needs no DDL; physical drop is a separate Admin cleanup. Each kind has one DDL template with a documented lock level (section 3). Destructive operations cannot be expressed, so "destructive changes are never silent" (ADR-0009) holds by construction. Identifiers come from validated metadata and are quoted (spec §15.4: "Generate identifiers from validated metadata").

## 3. Online-safe PostgreSQL DDL

### Lock facts ([explicit locking](https://www.postgresql.org/docs/current/explicit-locking.html), [ALTER TABLE](https://www.postgresql.org/docs/current/sql-altertable.html), [CREATE INDEX](https://www.postgresql.org/docs/current/sql-createindex.html))

| Operation | Lock | Rewrite / scan | Notes |
|---|---|---|---|
| `ALTER TABLE` (default for any subform not noted otherwise) | ACCESS EXCLUSIVE | n/a | "An ACCESS EXCLUSIVE lock is acquired unless explicitly noted." It is held only briefly if nothing is scanned, but it **queues behind** any long-running transaction and blocks everyone queued after it. |
| `ADD COLUMN` nullable, or with a non-volatile `DEFAULT` | ACCESS EXCLUSIVE (brief) | No rewrite (since [PG 11](https://www.postgresql.org/docs/release/11.0/)) | Volatile default, stored generated column, identity column, or a domain with constraints → **full table and index rewrite** |
| `ADD COLUMN` virtual generated column | ACCESS EXCLUSIVE (brief) | Never a rewrite | Virtual generated columns arrived in [PG 18](https://www.postgresql.org/docs/18/release-18.html) and are now the default |
| `ALTER COLUMN TYPE` | ACCESS EXCLUSIVE | Rewrite, **unless** the old type is binary-coercible to the new one and `USING` doesn't change the contents (e.g. `varchar`↔`text`). Indexes may still be rebuilt. | `int`→`bigint` is **not** binary-coercible **(unverified, but well known)**. It rewrites the table, so this "widen a type" case is not safe online. |
| `SET NOT NULL` | ACCESS EXCLUSIVE | Full scan, **unless** a valid `CHECK (col IS NOT NULL)` already proves it | PG 18 added `NOT VALID` for NOT NULL constraints |
| `DROP NOT NULL` | ACCESS EXCLUSIVE (brief) | None | The "make optional" relax case is cheap |
| `ADD CONSTRAINT … NOT VALID` then `VALIDATE CONSTRAINT` | add: ACCESS EXCLUSIVE (brief, or SHARE ROW EXCLUSIVE for FKs); validate: **SHARE UPDATE EXCLUSIVE** | Scan only during validate, which doesn't block reads or writes | An FK also locks the referenced table (SHARE ROW EXCLUSIVE to add, ROW SHARE to validate) |
| `CREATE INDEX` | SHARE | One scan | Blocks INSERT/UPDATE/DELETE for the whole build |
| `CREATE INDEX CONCURRENTLY` | SHARE UPDATE EXCLUSIVE | Two scans; waits for transactions that modified the table | **Cannot run in a transaction block.** On failure it leaves an **INVALID** index that "will still consume update overhead"; drop it and retry, or `REINDEX INDEX CONCURRENTLY` |

### Rules for the planner

1. **`SET LOCAL lock_timeout`** (for example 2–5 s) on every DDL transaction. Retry with backoff when it times out. `lock_timeout` "applies separately to each lock acquisition attempt" ([client config](https://www.postgresql.org/docs/current/runtime-config-client.html)). Without it, a DDL statement waiting behind a long transaction stalls every query on that table. Supabase gives the same advice: raise `lock_timeout` in the migration file when needed ([Supabase migrations](https://supabase.com/docs/guides/deployment/database-migrations)).
2. **Add columns nullable or with constant defaults only.** A "required" field added to an existing Entity is enforced by the server-side validator for new writes. In the database, use `CHECK (col IS NOT NULL) NOT VALID`, then backfill, then `VALIDATE`, then optionally `SET NOT NULL`, which skips the scan because the CHECK proves it.
3. **Indexes always `CONCURRENTLY`**, as separate non-transactional steps. The runner must detect and clean up INVALID indexes (`pg_index.indisvalid = false`) before it retries.
4. **Type widening:** allow only binary-coercible widenings in place (for example `varchar(n)`→`varchar(m>n)`/`text`, `numeric(p,s)` to an unconstrained `numeric` **(unverified)**). Anything else, such as `int`→`bigint`, is expand-and-contract: add a new column, dual-write, backfill in batches, switch reads, retire the old column.
5. **Expand-and-contract** is the only rename/remove path, and ADR-0018 already mandates it (new field, copy, Retire). The physical drop is a later Admin cleanup.
6. **DDL is transactional in PostgreSQL** except `CONCURRENTLY` operations. A plan is a sequence of steps, each either a transaction (many DDL statements, atomic) or a single non-transactional statement. The journal records each step so a half-applied plan can resume.
7. **Prepared statement invalidation:** after DDL, cached plans for `SELECT *` can fail with "cached plan must not change result type" **(unverified in this pass)**. Generated queries should name their columns.

### Dry run and audit

- **Dry run** comes free with a hand-rolled planner: the plan is the ordered list of SQL steps plus their lock levels and whether each rewrites or scans. The Reviewer approves that list (ADR-0009). An optional rehearsal runs the plan inside `BEGIN … ROLLBACK` against a staging copy. That doesn't work for `CONCURRENTLY` steps.
- **Audit:** write each step (plan hash, SQL, actor, start/end, outcome) to the tamper-evident audit (ADR-0023). Event triggers (`ddl_command_end`) could also catch out-of-band DDL **(unverified; not researched here)**.

## 4. Separate migration role

Facts ([RLS](https://www.postgresql.org/docs/current/ddl-rowsecurity.html), [CREATE ROLE](https://www.postgresql.org/docs/current/sql-createrole.html)):

- "Superusers and roles with the BYPASSRLS attribute always bypass the row security system." `NOBYPASSRLS` is the default.
- "Table owners normally bypass row security as well", unless the table has `FORCE ROW LEVEL SECURITY`.
- If RLS is enabled and no policy exists, "a default-deny policy is used".
- "Referential integrity checks … always bypass row security", which creates a possible covert channel across Applications through unique keys or FKs.

Suggested split (the role names are illustrative):

| Role | Owns | Can | Cannot |
|---|---|---|---|
| `egx_migrator` (per-environment) | Platform tables, `app_*` schemas and Managed Tables | DDL; `CREATE` on `app_*` schemas | Log in from the runtime; it is used only by the worker's migration job |
| `egx_runtime` | nothing | DML on granted tables; `SET LOCAL app.application_id` | DDL; it is **not** owner, not superuser, `NOBYPASSRLS` |

Because the runtime role does not own the tables, RLS applies to it without `FORCE`. Adding `FORCE ROW LEVEL SECURITY` anyway protects against owner-run jobs that touch data.

## 5. RLS with connection pooling and `SET LOCAL`

Facts ([SET](https://www.postgresql.org/docs/current/sql-set.html)):

- "The effects of SET LOCAL last only till the end of the current transaction, whether committed or not."
- If issued "outside of a transaction block", `SET LOCAL` "emits a warning and otherwise has no effect."
- `set_config(name, value, true)` is the function form and can be parameterised. Custom settings need a dotted name such as `app.application_id`.
- Npgsql resets pooled connections with `DISCARD ALL` on reuse by default. `No Reset On Close=true` turns this off ([Npgsql performance doc](https://www.npgsql.org/doc/performance.html)). Session-level `SET` could otherwise leak between pooled users.
- PgBouncer transaction pooling: `SET/RESET` "Never", session advisory locks "Never" ([PgBouncer features](https://www.pgbouncer.org/features.html)). `SET LOCAL` is not listed. It is transaction-scoped, so it is expected to be safe **(inferred)**.

Implications:

- **Every runtime database call must run inside an explicit transaction that starts with `set_config('app.application_id', $1, true)`.** Make this the only way to get a connection (a unit-of-work wrapper or an EF interceptor), and test it.
- Write policies so that a missing setting fails closed: `application_id = current_setting('app.application_id', true)::uuid`. Missing → NULL → no rows. Never write it as `OR current_setting(...) IS NULL`.
- **Correction (verified on PostgreSQL 19, see [rls-isolation.md](rls-isolation.md)):** after a transaction that set the GUC commits, a pooled session sees `''`, not NULL, and the plain cast throws `22P02` — fail-closed but an error. Real policies must be written `application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid`.
- Performance: wrap the setting in a scalar subselect, `(select current_setting(...))`, so PostgreSQL evaluates it once per statement (InitPlan) rather than per row. Lead every index on shared tables with `application_id`. Supabase measured 179 ms → 9 ms with the wrap, and 171 ms → <0.1 ms with an index on the policy column ([Supabase RLS performance](https://supabase.com/docs/guides/database/postgres/row-level-security-performance)).

## 6. Migrating a JSONB-backed Entity to a Managed Table (one-way switch, ADR-0009)

A suggested sequence. It is a design sketch, not a sourced fact.

1. **Plan.** Build the target table from the **union of every Data Model Version's fields** that exists in the Record Store for that Entity, **Retired fields included**. ADR-0018 keeps Retired data, and pinned instances may still read it. Every column is nullable at first. The Reviewer approves the plan and the Admin runs it (ADR-0009).
2. **Expand.** `CREATE TABLE` in `app_<x>` with the same Business Record id as the primary key. Add an `application_id` column too, and keep `data_model_version` per row so validation of old-Version records still works.
3. **Dual-write.** Flip an Entity flag to "migrating". Every write goes to both stores in the same transaction. One database means one transaction, so there is no distributed-commit problem. Reads still come from the Record Store.
4. **Backfill** in keyed batches (`INSERT … SELECT … FROM jsonb_to_record(...) ON CONFLICT (id) DO NOTHING`). Keep each transaction short and throttle the batches. Records that fail type conversion go to a quarantine report, and the switch stops there. Never coerce silently.
5. **Verify.** Compare row counts and per-row checksums of canonicalised values.
6. **Constrain.** Add CHECK/FK constraints `NOT VALID`, then `VALIDATE`; build indexes `CONCURRENTLY`.
7. **Cut over.** Under a short `lock_timeout`, flip the Entity's Storage Mode to Managed Table. Reads move to the table. Stop the JSONB writes.
8. **Contract.** Mark the Record Store rows as migrated (read-only). Physical deletion is a later Admin cleanup, under the same rule as ADR-0018's Retired-field drop.

Points that need design decisions:

- **Routing by current mode.** The data service must resolve Storage Mode from the Entity's current state, not from the Release a Workflow Instance is pinned to. Otherwise pinned instances keep writing to the JSONB store after cut-over. ADR-0009 requires that pinned instances "keep working across the switch".
- **Relationships to other Entities** that are still in the Record Store cannot be real FKs until both sides are Managed Tables.
- **Concurrency tokens.** Optimistic-concurrency versions (`xmin` or a version column) must carry over, or in-flight Human Tasks will hit false conflicts.
- **Form Submission snapshots** (ADR-0029) stay JSONB and are not migrated.

## 7. Prior art and reported failure modes

| Product | License | How user tables are stored | Failure mode relevant to us |
|---|---|---|---|
| Directus | **Monospace Sustainable Core License (MSCL-1.0-GPL)**: any use except "Competing Use"; becomes GPL-3.0 four years after each release ([license](https://directus.com/license)). Older versions were BSL 1.1 **(unverified)** | Collections "are database tables with additional metadata"; also introspects existing tables ([collections](https://directus.com/docs/guides/data-model/collections)) | Collection names and primary key types **cannot be changed** after creation. Schema snapshot → diff → apply defaults to **mirror mode, which includes deletions**; `mode=merge` is additive-only. Diff refuses a different Directus version or database vendor unless `force` is set ([schema API](https://directus.io/docs/api/schema)). |
| Supabase Studio | Apache-2.0 **(unverified in this pass)** | Real PostgreSQL tables, created from the dashboard | Dashboard edits on the remote database "bypass migration history" and make `db push` fail. Diff engines (`pg-delta`, legacy `migra`) skip or special-case managed schemas. Concurrent pushes conflict. `migration repair` updates only the tracking table ([migrations](https://supabase.com/docs/guides/deployment/database-migrations)). |
| Hasura v2 | Apache-2.0 for v2 core **(unverified)** | Real tables; SQL migrations plus separate metadata ([overview](https://hasura.io/docs/2.0/migrations-metadata-seeds/overview/)) | **Metadata inconsistency**: changing tables outside Hasura, or a failed migration, leaves metadata pointing at objects that no longer exist ("no such table/view exists in source") ([resolving inconsistencies](https://hasura.io/docs/2.0/migrations-metadata-seeds/resolving-metadata-inconsistencies/)) |
| NocoDB | **Sustainable Use License** ([repo](https://github.com/nocodb/nocodb)), not OSI open source | Spreadsheet-style UI over a metadata DB or external databases | Changes made directly in the external database need a manual **Meta Sync**. Field types can drift from database types ([sync](https://nocodb.com/docs/product-docs/data-sources/sync-with-data-source)). |
| Budibase | GPL-3.0; client and components MPL; paid features BSL ([repo](https://github.com/Budibase/budibase)) | Internal tables live in **CouchDB**, a separate database per app ([architecture](https://docs.budibase.com/docs/budibase-architecture)) | The internal database "does not support custom queries" ([data sources](https://docs.budibase.com/docs/data-sources)). This is the reporting weakness ADR-0004 avoids by rejecting a generic document store. |

The same failure shows up across these products: **metadata and the physical schema drift apart.** It happens when DDL runs outside the platform, when a migration fails partway, or when a diff mirrors deletions. Mitigations for EGX: the migration role is the only DDL path; the journal records every step; a drift check compares catalogs with the expected Data Model Version and blocks publishing on a mismatch; diffs never mirror deletions.

None of the five products publishes a documented online, lock-aware migration engine for user-defined tables **(based on the docs read; not exhaustive)**.

## 8. Risk list

| # | Risk | Severity | Mitigation |
|---|---|---|---|
| R1 | "Widen a type" (ADR-0018) can rewrite the table under ACCESS EXCLUSIVE (e.g. `int`→`bigint`) | High | The planner allows only binary-coercible widenings in place. Other widenings go through expand-and-contract via a new column. Consider choosing wide types up front (`bigint`, `numeric`, `text`). |
| R2 | Adding a *required* field to a populated Managed Table | Medium | NOT NULL is enforced by the server validator; database-side use CHECK `NOT VALID` → backfill → `VALIDATE`. |
| R3 | DDL queued behind a long transaction blocks all traffic | High | `lock_timeout` on every step, retry with backoff, and a `transaction_timeout`/`statement_timeout` budget for runtime transactions. |
| R4 | A failed `CREATE INDEX CONCURRENTLY` leaves an INVALID index | Medium | Runner detects and drops it before retrying; the journal marks the step. |
| R5 | `SET LOCAL` outside a transaction is silently a no-op | High | Connection access only through a transactional wrapper; fail-closed policies; negative tests (POC-06). |
| R6 | Runtime role owns tables or has `BYPASSRLS` | Critical | The role split in section 4, plus a startup self-check that queries `pg_roles` and the table owners. |
| R7 | **Managed Tables are protected only by schema grants.** If one `egx_runtime` role has grants on every `app_*` schema, separation depends on code choosing the right schema | High | Either add RLS (`application_id` column) to Managed Tables too, or use a per-Application role selected with `SET LOCAL ROLE`. A design decision is needed (see ADR-0005). |
| R8 | FK/unique checks bypass RLS (covert channel) | Low | Never put cross-Application FKs or unique constraints on shared tables without `application_id` in the key. |
| R9 | Storage Mode switch: pinned instances keep writing to JSONB after cut-over | High | Route by the Entity's current mode; dual-write window; tests that pin an old instance across the switch. |
| R10 | Metadata/schema drift (the main prior-art failure) | High | Only the migration role can run DDL; drift check before publish and promote (ADR-0035). |
| R11 | Licensing: Liquibase FSL, Atlas Pro proprietary, Directus MSCL, NocoDB SUL | Medium | Hand-roll the planner. If a tool is adopted, use the Atlas Community build (Apache-2.0) only. |
| R12 | Prepared/cached plans break after DDL | Low | Explicit column lists in generated SQL; test publish under load. |

## 9. Accepted ADRs these findings touch

- **ADR-0018 (additive-only)**: still sound for Rollback safety. But "widen a type" is not always an online-safe operation for Managed Tables (R1), and "add a field" needs a rule for required fields (R2). Suggest a follow-up ADR or amendment that lists the allowed in-place widenings.
- **ADR-0005 (per-Application schemas + RLS)**: holds for shared tables if the role rules in section 4 are followed. For Managed Tables, "grants per schema" isolates only if the runtime connects with a per-Application role. Otherwise there is no database-enforced isolation for Managed Tables (R7). **Open question; raise as an issue.**
- **ADR-0009 (two Storage Modes, one-way switch)**: feasible online in one database (section 6). It needs mode routing by the Entity's current state (R9), and the generated table must include Retired fields.
