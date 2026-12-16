Implements #93: Data Operations and the Run Data Operation Activity (Oracle, PostgreSQL).

## What is built

- **Definition + validator** (`DataOperations.cs`): `DataOperation`, `DataOperationKind` (`sql`, `oracle-sql`), shared `DataOperationValidator` called by both Publish and runtime, `ValidateSql` with the tokenizer as the parser. Maxima: 60 s timeout, 5 000 rows. Drafts stored with `DefinitionKind.DataOperation` through `SaveDraftAsync` (no migration: `kind` has no DB CHECK).
- **Seam** (`IDataSourceConnector` + `OperationResult`): `Ok`, `Timeout`, `Refused`, `SourceError`, `InvalidResult`. #94 adds the other kinds.
- **PostgreSQL kind** (`SqlConnector`): tokenizer skips quoted strings/identifiers, line/block comments and dollar-quoted bodies; rewrites top-level `:name` to `@name`, rejects top-level `;` and `||`. Validates before opening a connection, so runtime refuses with `Refused("concatenated_sql")`. Data Source via `IDataSources` (settings keys `host`, `port`, `database`, `username`), password via `ISecretStore.ResolveAsync(source.SecretReference)`, host checked with `IEgressGuard.CheckAsync(source, new Uri("tcp://" + host + ":" + port))`; Npgsql points at the checked `Address` (Npgsql 10 cannot consume a pre-opened Stream). Reader drained (maxRows + 1) before commit.
- **Oracle kind** (`OracleSqlConnector`): `Oracle.ManagedDataAccess.Core` 23.26.401 — the recorded ADR-0050 exception; row added to `docs/dependency-register.md` before the `PackageReference`. Bound `:name` parameters only (`BindByName`); driver row registered before the `sql` row. No Oracle container: tests use the PostgreSQL kind and fakes.
- **Test action** `POST /api/admin/applications/{applicationId:guid}/data-operations/{key}/run`: cookie session with CSRF (not `PlatformAdminPolicy`), then platform Admin or `ActorAuthorization.MayAsync(... m => m.Creator || m.Reviewer)`; anyone else gets 403 `creator_required`. Production source → 409 `production_source_refused`. Rows pinned to `Math.Min(operation.MaxRows, 20)`. `data_operation.tested` audited through `audit.append` in the same transaction, with input **names** only — never values.
- **`IIntegrations.RunAsync`** (for #158): resolves the published definition through `IApplications` (not the table directly), validates, dispatches to the keyed connector, trims to `MaxRows`.
- **`RunDataOperationActivity`** (registered via `AddPlatformActivities`, #173): single call to `IIntegrations.RunAsync`, inputs mapped from Workflow variables, each declared output becomes a Workflow variable named `output.Name`, pinned to its release's definition. No retry of its own — #95 adds the `RetryPolicy`; a non-idempotent operation makes exactly one call.
- **Editor panel**: `DataOperationSettingsPanel` (mounted in the editor by #179-a) + Arabic/English strings.

## Acceptance criteria → proving tests

| Criterion | Test | Result |
|---|---|---|
| String-concatenated SQL rejected | `DataOperationTests.Concatenated_sql_is_rejected` (Publish + runtime refusal) | ✅ |
| Timeouts and row limits enforced | `DataOperationSqlConnectorTests.Timeout_and_row_cap`, `DataOperationApiTests.Row_cap` | ✅ |
| Outputs become Workflow variables | `DataOperationActivityTests.Outputs_to_variables` | ✅ |
| Test action runs against a non-production Data Source | `DataOperationApiTests.Production_source_refused`, `DataOperationApiTests.Test_run_requires_creator_and_is_audited` | ✅ |
| `readOnly` Operation on a writable source refused at Publish | `DataOperationTests.Read_only_mismatch` (shared validator through the `IDataOperationValidator` seam) | ✅ |
| Non-idempotent write never retried | `DataOperationActivityTests.No_retry_non_idempotent` (Timeout → Fault, exactly 1 call) | ✅ |
| Editor settings render | vitest `Editor_settings_render` | ✅ |
| Publish rules (all 10 error codes, incl. an `oracle-sql` case) | `DataOperationTests.Publish_rules` | ✅ |
| Parameter binding, single statement, tokenizer skipping | `DataOperationSqlConnectorTests.Parameter_binding_and_single_statement` | ✅ |

Filtered loop `dotnet test src/EgxGenesis.Api.Tests --filter "FullyQualifiedName~DataOperation"`: 23 passed (8 s) before the rebase below; after rebasing onto `origin/main` (34f52f5), the 18 module-level tests pass again — the 5 PostgreSQL-backed ones are blocked locally by the shared database's migration ledger (see Notes), so CI's fresh database is the gate for them. `EndpointAuthorizationTests` and architecture tests green locally before the rebase; architecture green after.

## Notes

- Integrations now references Applications (the seam direction the issue prescribes); Applications does **not** reference Integrations. Architecture tests stay green.
- The Test route required no allowlist change: it demands an authenticated cookie session (`EndpointAuthorizationTests` green).
- WorkflowEngine was not touched; the Activity registers through the existing `AddPlatformActivities` list (#163's parallel work on `WorkflowEngine.cs` is untouched).
- CodeGraph is not installed in this worktree (no `.codegraph/` folder, no `codegraph` binary); navigation used grep and direct reads per the executor guide fallback.
- Pre-rebase `scripts/test.sh` fast suite: 1026/1030 passed, 4 failures all environmental, none caused by this branch: three `ServiceIdentityTests` got `route_not_found` on the runtime claims route (shared-DB/Keycloak restart state), and `SharedTableIsolationTests` sees an extra `applications.enabled_plugins` table created in the shared database by another worker's local migration 035 — main's `035_ddl_grants.sql` now checksum-conflicts with that ledger row, so after rebasing onto main no branch can initialise the PostgreSQL-backed test fixtures locally until the shared database is reconciled. CI's per-job database is unaffected; flagging for whoever owns the shared containers.
- Rebased onto `origin/main` (34f52f5); single conflict in `ReleaseEndpoints.cs` publish handler resolved by keeping both injected parameters (`DdlClient ddl` from main, `IDataOperationValidator dataOperations` from this branch).

🤖 Generated with [Claude Code](https://claude.com/claude-code)
