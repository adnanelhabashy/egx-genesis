# Elsa Workflows 3: capability and fit check

Research for issue #2. Researched 2026-12-06 against Elsa **3.10.3** (latest stable, released 2026-11-26), read from tag `3.10.3` of [elsa-workflows/elsa-core](https://github.com/elsa-workflows/elsa-core/tree/3.10.3) and the official docs repo [elsa-workflows/elsa-gitbook](https://github.com/elsa-workflows/elsa-gitbook) (published at [docs.elsaworkflows.io](https://docs.elsaworkflows.io/)). Source paths below are relative to the `3.10.3` tag unless a link says otherwise.

**Verdict: Elsa fits.** P1 verified Human Task resume through the platform outbox; P2 verified Elsa Studio draft-only behind Keycloak with Draft export into a Release. Multi-node operation without a new message broker remains a separate Phase 0 check (ADR-0033). [P1 result in ADR-0013](../adr/0013-platform-owns-human-tasks.md#phase-0-p1-result) · [P2 result in ADR-0026](../adr/0026-developers-build-workflows-in-elsa-studio.md#phase-0-p2-result)

P1 pins Elsa 3.7.1 for its tests. The published Elsa Workflow Core 3.10.3 package requires `JsonSchema.Net` 9.4.0, which ADR-0050 excludes because its publisher binaries carry a maintenance-fee EULA. Any newer Elsa version needs a dependency review before it is pinned. The API details below describe the 3.10.3 source. [Elsa 3.10.3 package manifest](https://api.nuget.org/v3-flatcontainer/elsa.workflows.core/3.10.3/elsa.workflows.core.nuspec)

How much to trust each source: source code is the strongest evidence. The gitbook docs are official but some pages are marked "simplified illustration", and their code snippets do not always match the source (for example, the lock key in the clustering guide). Where the docs and the source disagree, this note follows the source.

## Fact sheet

| Item | Finding | Source |
|---|---|---|
| Latest stable | Core 3.10.3 (2026-11-26); 3.6.4 is a maintained patch line | [releases](https://github.com/elsa-workflows/elsa-core/releases) |
| Repo layout | From 3.10, Core, Studio, Extensions, Apps and Templates live in one monorepo (`core/`, `studio/`, `extensions/`). The old `elsa-studio` and `elsa-extensions` repos stop at 3.9.0, but NuGet `Elsa.Studio` is at 3.10.3. | root tree; [nuget Elsa.Studio](https://www.nuget.org/packages/Elsa.Studio) |
| License | MIT for Core, Studio and Extensions (`LICENSE`; GitHub reports MIT for all three repos) | [LICENSE](https://github.com/elsa-workflows/elsa-core/blob/3.10.3/LICENSE) |
| Commercial | "Elsa+" sells training, support and premium tooling separately. No module in the open repos is under a non-MIT license. | README "Professional Support" |
| .NET 10 | Targets `net8.0;net9.0;net10.0`; `global.json` pins SDK 10.0.100; EF Core 10.0.9 and Npgsql EF 10.0.2 for net10 | `global.json`, `Directory.Packages.props`, ROADMAP "Current Foundations" |
| Cadence | About 1 to 3 releases a month in 2026 (3.6 in Mar, 3.7 in May, 3.8 in Sep, 3.9 in Oct, 3.10 in Nov), with frequent patch trains | releases list |
| Bus factor | **High risk.** `sfmskywalker` (Sipke Schoenmaker) has about 8.8k commits; the next contributor has 233. Since June 2026, most commits come from him plus bot or agent accounts. | [contributors API](https://api.github.com/repos/elsa-workflows/elsa-core/contributors) |
| Churn | Package renames between minors (e.g. `Elsa.EntityFrameworkCore.PostgreSql` stops at 3.5.3; it is `Elsa.Persistence.EFCore.PostgreSql` from 3.6). The permission model was changed in a breaking way after 3.8.0-rc2. ROADMAP says to upgrade all repos together. | NuGet; ROADMAP |

## Answers to each check

### 1. Human Task suspend/resume (bookmarks, stimulus, correlation)

- An activity suspends by creating a **bookmark**. Bookmarks are persisted (`IBookmarkStore`, EF `BookmarkStore`) and identified by id plus a deterministic stimulus hash.
- Resume APIs (`Elsa.Workflows.Runtime/Contracts`):
  - `IWorkflowResumer.ResumeAsync(bookmarkId, input)` resumes one bookmark directly. Overloads take a stimulus, a `workflowInstanceId` or a `BookmarkFilter`.
  - `IStimulusSender.SendAsync(activityTypeName, stimulus, metadata)` resumes whatever matches the stimulus. It can also start new instances.
  - `IBookmarkQueue.EnqueueAsync(NewBookmarkQueueItem)` stores a durable resume request in the EF `BookmarkQueueStore`. `IBookmarkQueueWorker` processes it later, and failed items go to a dead-letter store (`IBookmarkQueueDeadLetterStore`).
- Workflow instances carry a `CorrelationId`, and bookmarks can be filtered by it. Elsa also has activation strategies (`Singleton`, `CorrelatedSingleton`, `Correlation`), which are now atomic with a distributed lease on `main` (ROADMAP, [#8179](https://github.com/elsa-workflows/elsa-core/pull/8179)).
- Fit with ADR-0013: the platform defines a custom "Wait for Human Task" activity whose bookmark payload is the Human Task id. On completion, the platform writes a resume request to its outbox. After commit the worker resolves the bookmark on the server and resumes it with the recorded outcome.
- Elsa 3.8.4+ ships its own **`Elsa.UserTasks`** module (durable tasks, lifecycle APIs, guest invitations, a Studio workbench). ADR-0013 says the platform owns Human Tasks, so **do not enable it**. Otherwise there would be two task models.

### 2. PostgreSQL persistence; sharing a database or schema

- Providers: `Elsa.Persistence.EFCore.PostgreSql` (EF Core, the mature path, with migrations) and `Elsa.Persistence.VNext.PostgreSql` (a newer document-style store; treat it as immature). Quartz has `Elsa.Scheduling.Quartz.EFCore.PostgreSql`.
- **Sharing a database works.** `ElsaDbContextOptions.SchemaName` sets the schema (default `"Elsa"`), and `MigrationsHistoryTableName` is configurable (`Elsa.Persistence.EFCore.Common/ElsaDbContextOptions.cs`, `ElsaDbContextBase.cs`). Elsa can therefore live in its own schema inside the platform's PostgreSQL database, as ADR-0002 requires.
- Migrations run at startup by default (`RunMigrationsStartupTask`). For production, plan to generate the SQL scripts and apply them through the platform's own migration process. This is unverified; check it in Phase 0.

### 3. Enlisting Elsa in an externally owned PostgreSQL transaction (ADR-0013)

**P1 verified enlistment with sequential connections and selected the platform outbox for Human Task completion.**

- Every Elsa EF store opens a fresh `DbContext` per operation through `IDbContextFactory` (`Elsa.Persistence.EFCore.Common/Store.cs`). There is no API that accepts an external `DbConnection` or `DbTransaction`.
- Elsa's own commit boundary is an **ambient** `System.Transactions` scope: `EFCoreWorkflowCommitTransaction` uses `new TransactionScope(TransactionScopeOption.Required, ReadCommitted, AsyncFlow.Enabled)` (`Elsa.Persistence.EFCore/Modules/Runtime/EFCoreWorkflowCommitTransaction.cs`). Because the option is `Required`, Elsa **joins an outer `TransactionScope`** that the platform opens.
- Npgsql enlists automatically in ambient scopes. If connections to the same database are opened and closed **one at a time** inside the scope, Npgsql reuses one physical connection, so no distributed transaction is needed. Two connections open **at the same time** escalate to a distributed transaction. That is supported on Windows only (.NET 7+), and Npgsql discourages relying on it ([Npgsql basic usage: transactions](https://www.npgsql.org/doc/basic-usage.html)).
- The P1 spike shared a `TransactionScope` using sequential connections and the same connection string. Direct resume consumed the bookmark and ran the following Activity inline. Background dispatch could resume before the caller committed.
- `IBookmarkQueue.EnqueueAsync` enlisted its durable resume request. The bookmark stayed present until the worker resumed and persisted the Workflow Instance after commit. The platform outbox supplies the reconciliation and Human Task idempotency required by ADR-0013.

### 4. Programmatic definitions: format, versioning, publish APIs

- Definitions are JSON (`WorkflowDefinitionModel`) and can also be written as C# (`WorkflowBase`) or ElsaScript (an experimental DSL). REST endpoints are under `Elsa.Workflows.Api/Endpoints/WorkflowDefinitions/`: `Post` (save, with an optional `publish` flag), `Publish`, `Retract`, `Import`, `ImportFiles`, `Export`, `BulkPublish`, `Version`, `DeleteVersion`. In-process, `IWorkflowDefinitionPublisher` offers `NewAsync`, `SaveDraftAsync`, `PublishAsync`, `CreateInitialAsync` and more.
- Versioning: one `DefinitionId` with many versions, flagged `IsLatest` and `IsPublished`. A running instance references its exact definition version, which fits ADR-0006 pinning. Old published versions remain resolvable for running instances.
- Since ADR-0026, the platform no longer translates its own graph into Elsa. It **exports the Elsa JSON** from Studio and packages it. `Export` (GET, `workflows/definitions:view`) gives the JSON, and `Import` always saves as a **draft** (`Publish = false` in `Import/Endpoint.cs`). Promoting into production (ADR-0035) therefore becomes "import as draft, then publish through a platform-owned call", which is clean.
- Caveat: the JSON references activity type names and versions and the expression languages used. The target environment must have the same custom activities registered. Validate this on package import.

### 5. Multi-node operation (ADR-0033)

- Install `Elsa.Workflows.Runtime.Distributed` (`runtime.UseDistributedRuntime()`). It wraps every run and delete in a distributed lock keyed `workflow-instance:{id}` (`Services/DistributedWorkflowClient.cs`) and routes obsolete resume/trigger APIs through the same locked client; the bookmark-queue worker takes one cluster-wide lock, so only one node drains the queue at a time.
- Locks use Medallion `IDistributedLockProvider`. The **default is local-only** (file system); wire `runtime.DistributedLockProvider = _ => new PostgresDistributedSynchronizationProvider(connectionString)` for PostgreSQL advisory locks — no new infrastructure (`DistributedLockingOptions.LockAcquisitionTimeout` defaults to 10 minutes; `WorkflowRuntimeFeature.DistributedLockProvider` is the knob). **P3 verified**: a PostgreSQL advisory lock held by the test blocked direct bookmark resume on both independent workers. After release, concurrent resume calls executed one Activity.
- Timers: the default `LocalScheduler` is in-memory per node, so a node loss loses its timers. Use the **Quartz scheduler with a clustered PostgreSQL job store** — the packages live in the [elsa-extensions](https://github.com/elsa-workflows/elsa-extensions) repo (tag-pinned with core): `UseScheduling(s => s.UseQuartzScheduler())` swaps `IWorkflowScheduler`, and `elsa.UseQuartz(q => q.UsePostgreSql(connectionString, useClustering: true))` stores jobs in a `quartz` schema of the same database with EF migrations at startup. **P3 verified**: a Quartz trigger listener recorded one firing with both workers running and one in a separate scenario where the scheduling process was killed before the timer was due. The surviving worker finished that Workflow Instance.
- Definition-cache invalidation: a broker is **not** needed. Elsa 3.7.1 caches definitions per host in two layers — `CachingWorkflowDefinitionService` (per-definition keys under `WorkflowChangeToken:{id}`) and `CachingWorkflowDefinitionStore` (filter-hash keys under one class-level token) — and a node's own writes invalidate that node only. The ADR-0045 refresh Endpoint must call both on each host: `IWorkflowDefinitionCacheManager.EvictWorkflowDefinitionAsync(id)` + `ICacheManager.TriggerTokenAsync(typeof(CachingWorkflowDefinitionStore).FullName)`. **P3 verified**: new Workflow Instances on both workers kept using the cached Workflow Version until both evictions ran. An earlier Workflow Instance stayed pinned to its original Version. `management.UseCache()` must be enabled (it is opt-in).
- Stimulus routing: bookmarks are matched by hash of **(full activity type name, stimulus, activity instance id)** — `nameof(Activity)` does not match a bookmark created by a custom activity; use `typeof(MyActivity).FullName`. `IStimulusSender.SendAsync` falls back to enqueueing a queue item when nothing matches (deduplicated later), so a mismatch fails silently.
- **P3 restart**: a paused Workflow Instance retained its bookmark in PostgreSQL after both worker processes exited. It resumed after two fresh processes started. Each worker has its own process-local Quartz logger and caches.
- Maturity: ROADMAP lists as open "scheduler/message reliability hardening for clustered production workloads", bookmark races, duplicate dispatch, and crash recovery ([#4833](https://github.com/elsa-workflows/elsa-core/issues/4833), [discussion #5857](https://github.com/elsa-workflows/elsa-core/discussions/5857)). Multi-node Elsa works, but it is not yet "boring".

### 6. Elsa Studio: technology, embedding, license

- Studio is **Blazor**, either Blazor Server or WebAssembly hosts. It is MIT, ships in the same monorepo and is versioned in lockstep with Core.
- Embedding in React is possible via **custom elements** (`Elsa.Studio.Host.CustomElements`): `elsa-workflow-definition-editor`, `-definition-list`, `-instance-list`, `-instance-viewer`, and `elsa-backend-provider`. This needs a bearer token or API key in the browser ([custom-elements guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/studio/integration/custom-elements.md)), which conflicts with ADR-0025 (tokens stay on the server). A React port, [`elsa-studio-react`](https://github.com/elsa-workflows/elsa-studio-react), was created in October 2026; it has 2 stars, no license file and no releases, so do not use it.
- Under ADR-0026, Studio runs **standalone** (Blazor Server), outside production, which avoids both problems.

### 7. Restricting Studio to saving Drafts only (ADR-0026)

**Yes, enforced server-side by permission — with one gap at the pinned version, closed by the platform.** P2 verified this against the pinned **3.7.1**, whose permission names are the older `verb:resource` form (`publish:workflow-definitions`); 3.10.3 renamed them to `{resource}:{verb}` (`workflows/definitions:publish`) with identical semantics.

- `POST /workflow-definitions` (save) requires `write:workflow-definitions`. **3.7.1 does not re-check a publish permission when the body sets `publish: true`** (`Post/Endpoint.cs` runs `PublishAsync` on the write permission alone); upstream added that extra check only after 3.8.0-rc2. Since every 3.8+ release depends on the JsonSchema.Net version ADR-0050 excludes, EGX keeps 3.7.1 and a FastEndpoints preprocessor requires `publish:workflow-definitions` on the bound save request whenever it requests Publish. Dropping the guard is an upgrade task.
- `POST /workflow-definitions/{id}/publish` requires `publish:workflow-definitions`; retract and bulk publish/retract require `retract:workflow-definitions` / `publish:workflow-definitions`; delete requires `delete:workflow-definitions`; import requires `write:workflow-definitions` and **always saves a draft** (`Publish = false` in `Import/Endpoint.cs`).
- Enforcement is FastEndpoints' claim check: the principal needs a `permissions` claim holding the string. EGX maps realm roles to those claims in a claims transformation at the API boundary — Creator/Admin: read+write; Reviewer: read; **nobody interactive: publish or retract**.
- Handing a Draft to the release process: `GET /workflow-definitions/{id}/export` (needs `read:workflow-definitions`) returns the definition JSON. The platform stores it in the Application Package, imports it in production (always as a draft) and publishes it with the Release service identity that holds `publish:workflow-definitions` (ADR-0035). Elsa’s importer preserves the definition identity and version-row ID and assigns a target sequence starting at 1 for a new definition. The Application Package carries the source Workflow Version. P2 verifies that the Release manifest retains that Version and resolves the exact published Elsa row by ID.
- Still open for later spikes: that `ImportFiles`, `UpdateReferences`, `Dispatch`/`Execute` and the Alterations module have no publish side effect.

### 8. Studio behind Keycloak OIDC

**Yes.** Headless Chromium signed in as a Creator through Keycloak 26.8 and saved an Activity-bearing Draft in Elsa Studio 3.7.1. Observed specifics:

- The module sets up a cookie session (`/signin-oidc`, `/signout-callback-oidc`) and attaches the **user's OIDC access token** to backend API calls (`OidcAuthenticatingApiHttpMessageHandler`). Its cookie is hardcoded `Secure`, so the host must serve TLS.
- .NET 10's OIDC handler negotiates **PAR** and Keycloak answers the authorization response in **`form_post`** mode; both work against Keycloak 26.8.
- Keycloak realm cookies are `Secure`, so any non-browser driver must keep its own jar over plain http.
 Elsa authorizes the **`permissions` claim**, not ASP.NET roles; EGX maps `realm_access.roles` to permissions in the host (ADR-0015). Realm roles reach the ID token only through a `oidc-usermodel-realm-role-mapper` on the studio client; access tokens carry the standard nested `realm_access` claim.
- Audience mappers **silently drop an audience whose client does not exist in the realm** — the API audience needs an anchor client. The API hosts validate `aud` explicitly.
- Design-role gating happens at the studio host endpoint policy, before any Elsa API call; an authenticated non-design user is redirected to the denied path.

### 9. HTTP activities and disabling public routing

- `HttpEndpoint` routes are served by Elsa's HTTP workflows middleware under a base path (default `/workflows`). `Authorize` **defaults to false**, so endpoints are public unless set otherwise. The Elsa management API under `/elsa/api` is secured separately ([HTTP endpoint security guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/security/http-endpoint-security.md)).
- For EGX, runtime Endpoints go through the platform dispatcher (ADRs 0008, 0019, 0030), not Elsa. **Do not enable Elsa's HTTP module or middleware** in the platform or worker hosts, and leave `HttpEndpoint` and `WriteHttpResponse` out of the activity set Creators see. Unverified: whether the descriptor list can be filtered per host without removing the module. Spike it, and otherwise block it with a publish-time lint on import.

## Risks

1. **Bus factor and churn** (high). Elsa is effectively one maintainer plus AI agents; there are package renames and breaking permission changes between minors. Mitigation: pin exact versions, upgrade deliberately once or twice a year, keep Elsa behind ADR-0013's small seam, and budget for upgrade work.
2. **Shared Elsa transactions depend on sequential connections** (medium). P1 verified enlistment with the same connection string. Human Task completion uses the platform outbox to keep Activities after commit.
3. **Clustered-mode maturity** (medium). Elsa's own roadmap lists bookmark races, duplicate dispatch, timer reliability and recovery as open. Mitigation: Quartz clustered on PostgreSQL, PostgreSQL advisory locks, idempotent Activities (ADR-0040), and a two-node soak test in Phase 0.
4. **New infrastructure for cache invalidation** (medium). RabbitMQ or Proto.Actor may be needed for multi-node definition caches. Decide in the spike.
5. **Workflow code expressions run with worker privileges** (known, accepted in ADR-0026). Elsa ROADMAP item [#7096](https://github.com/elsa-workflows/elsa-core/issues/7096) confirms that script trust boundaries are still being documented.
6. **Default credentials and public endpoints.** The reference images ship `admin/password` and a committed JWT key. `HttpEndpoint` is anonymous by default. Hardening checklist: disable Elsa Identity's default admin, inject the signing key as a secret, and turn the HTTP module off.

## Showstoppers

None found.

## Effect on accepted ADRs

- **ADR-0026: not reopened (P2 PASS).** Draft-only is enforceable through the publish permission plus the platform's save-with-publish guard at 3.7.1, and the Release manifest preserves the source Version and pins the imported Elsa row.
- **ADR-0013: P1 selected the platform outbox.** The worker resumes the bookmark after commit and reconciliation handles pending resumes.
- **ADR-0033: holds**, but needs Quartz clustering and possibly a message broker (RabbitMQ) for cache invalidation. If a broker is added, record it in a new ADR, since it adds an operated component on top of ADR-0001 and ADR-0010.
- **ADR-0002, 0006, 0035: consistent.** Postgres in its own schema, version-pinned instances, and draft import in production all match.
