# Elsa Workflows 3: capability and fit check

Research for issue #2. Researched 2026-12-06 against Elsa **3.10.3** (latest stable, released 2026-11-26), read from tag `3.10.3` of [elsa-workflows/elsa-core](https://github.com/elsa-workflows/elsa-core/tree/3.10.3) and the official docs repo [elsa-workflows/elsa-gitbook](https://github.com/elsa-workflows/elsa-gitbook) (published at [docs.elsaworkflows.io](https://docs.elsaworkflows.io/)). Source paths below are relative to the `3.10.3` tag unless a link says otherwise.

**Verdict: Elsa fits, with no showstopper found.** Every accepted ADR that depends on Elsa (0002, 0006, 0013, 0026, 0033, 0035) can be met on paper. Two items still need a Phase 0 spike before they count as proven: the single-transaction resume in ADR-0013, and multi-node operation without a new message broker (ADR-0033).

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
- Fit with ADR-0013: the platform defines a custom "Wait for Human Task" activity whose bookmark payload is the Human Task id. On completion, the platform resolves the bookmark id on the server and calls `ResumeAsync(bookmarkId, outcome)`, or better, enqueues the resume through `IBookmarkQueue` so the following Activities run after commit in the worker.
- Elsa 3.8.4+ ships its own **`Elsa.UserTasks`** module (durable tasks, lifecycle APIs, guest invitations, a Studio workbench). ADR-0013 says the platform owns Human Tasks, so **do not enable it**. Otherwise there would be two task models.

### 2. PostgreSQL persistence; sharing a database or schema

- Providers: `Elsa.Persistence.EFCore.PostgreSql` (EF Core, the mature path, with migrations) and `Elsa.Persistence.VNext.PostgreSql` (a newer document-style store; treat it as immature). Quartz has `Elsa.Scheduling.Quartz.EFCore.PostgreSql`.
- **Sharing a database works.** `ElsaDbContextOptions.SchemaName` sets the schema (default `"Elsa"`), and `MigrationsHistoryTableName` is configurable (`Elsa.Persistence.EFCore.Common/ElsaDbContextOptions.cs`, `ElsaDbContextBase.cs`). Elsa can therefore live in its own schema inside the platform's PostgreSQL database, as ADR-0002 requires.
- Migrations run at startup by default (`RunMigrationsStartupTask`). For production, plan to generate the SQL scripts and apply them through the platform's own migration process. This is unverified; check it in Phase 0.

### 3. Enlisting Elsa in an externally owned PostgreSQL transaction (ADR-0013)

**Possible in principle, but fragile. Spike it in Phase 0 and keep the ADR's fallback ready.**

- Every Elsa EF store opens a fresh `DbContext` per operation through `IDbContextFactory` (`Elsa.Persistence.EFCore.Common/Store.cs`). There is no API that accepts an external `DbConnection` or `DbTransaction`.
- Elsa's own commit boundary is an **ambient** `System.Transactions` scope: `EFCoreWorkflowCommitTransaction` uses `new TransactionScope(TransactionScopeOption.Required, ReadCommitted, AsyncFlow.Enabled)` (`Elsa.Persistence.EFCore/Modules/Runtime/EFCoreWorkflowCommitTransaction.cs`). Because the option is `Required`, Elsa **joins an outer `TransactionScope`** that the platform opens.
- Npgsql enlists automatically in ambient scopes. If connections to the same database are opened and closed **one at a time** inside the scope, Npgsql reuses one physical connection, so no distributed transaction is needed. Two connections open **at the same time** escalate to a distributed transaction. That is supported on Windows only (.NET 7+), and Npgsql discourages relying on it ([Npgsql basic usage: transactions](https://www.npgsql.org/doc/basic-usage.html)).
- In practice, the platform's own work (Human Task update and outbox) must also run through an ambient `TransactionScope` with the **identical connection string**, and no two connections may be open at once. On Linux, any accidental overlap fails at runtime. The single transaction should cover only `IBookmarkQueue.EnqueueAsync` (recording the resume request), not a synchronous `ResumeAsync`, which runs Activities inline.
- **Unverified (spike):** whether `EnqueueAsync` resumes inline when the bookmark already exists. Its XML doc says "If matching bookmarks are already present, they are resumed immediately". If it does, the transaction would include activity execution, which ADR-0013 forbids, and the ADR's fallback (separate commits, outbox, idempotent resume keyed on the Human Task id, reconciliation) applies.

### 4. Programmatic definitions: format, versioning, publish APIs

- Definitions are JSON (`WorkflowDefinitionModel`) and can also be written as C# (`WorkflowBase`) or ElsaScript (an experimental DSL). REST endpoints are under `Elsa.Workflows.Api/Endpoints/WorkflowDefinitions/`: `Post` (save, with an optional `publish` flag), `Publish`, `Retract`, `Import`, `ImportFiles`, `Export`, `BulkPublish`, `Version`, `DeleteVersion`. In-process, `IWorkflowDefinitionPublisher` offers `NewAsync`, `SaveDraftAsync`, `PublishAsync`, `CreateInitialAsync` and more.
- Versioning: one `DefinitionId` with many versions, flagged `IsLatest` and `IsPublished`. A running instance references its exact definition version, which fits ADR-0006 pinning. Old published versions remain resolvable for running instances.
- Since ADR-0026, the platform no longer translates its own graph into Elsa. It **exports the Elsa JSON** from Studio and packages it. `Export` (GET, `workflows/definitions:view`) gives the JSON, and `Import` always saves as a **draft** (`Publish = false` in `Import/Endpoint.cs`). Promoting into production (ADR-0035) therefore becomes "import as draft, then publish through a platform-owned call", which is clean.
- Caveat: the JSON references activity type names and versions and the expression languages used. The target environment must have the same custom activities registered. Validate this on package import.

### 5. Multi-node operation (ADR-0033)

- Install `Elsa.Workflows.Runtime.Distributed` (`DistributedRuntimeFeature`). It wraps every run, resume and delete in a distributed lock keyed `workflow-instance:{id}` (`Services/DistributedWorkflowClient.cs`), and it adds a distributed bookmark-queue worker and distributed definition reload/refresh.
- Locks use Medallion `IDistributedLockProvider`. The **default is local-only** (file system or noop). At startup, `DistributedRuntimeLockProviderValidator` logs a warning about this and recommends Redis, SQL Server or **PostgreSQL**. `DistributedLock.Postgres` 1.3.0 is in the package set, so PostgreSQL advisory locks need no new infrastructure. `DistributedLockingOptions.LockAcquisitionTimeout` defaults to 10 minutes.
- Timers: the default `LocalScheduler` is in-memory per node, so **every node fires the same timer** (gitbook [clustering guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/clustering/README.md)). Use the **Quartz scheduler with a clustered PostgreSQL job store** (`Elsa.Scheduling.Quartz.EFCore.PostgreSql`, Quartz 3.15.1). This matters for ADR-0034 reminders and escalations.
- Definition-cache invalidation across nodes needs **MassTransit (RabbitMQ or Azure Service Bus) or a Proto.Actor cluster** (clustering guide). Neither exists in our ADRs. Options: (a) add RabbitMQ, which is self-hostable and fits ADR-0010 but is a new component to operate; (b) use Proto.Actor; (c) spike whether definitions in our model change only at Release import, so a reload on import plus short cache expiry is enough. MassTransit is pinned at 8.5.7 (Apache-2.0). ROADMAP lists a "MassTransit v9 strategy" as open; v9 is commercially licensed, so watch this.
- Maturity: ROADMAP lists as open "scheduler/message reliability hardening for clustered production workloads", bookmark races, duplicate dispatch, and crash recovery ([#4833](https://github.com/elsa-workflows/elsa-core/issues/4833), [discussion #5857](https://github.com/elsa-workflows/elsa-core/discussions/5857)). Multi-node Elsa works, but it is not yet "boring".

### 6. Elsa Studio: technology, embedding, license

- Studio is **Blazor**, either Blazor Server or WebAssembly hosts. It is MIT, ships in the same monorepo and is versioned in lockstep with Core.
- Embedding in React is possible via **custom elements** (`Elsa.Studio.Host.CustomElements`): `elsa-workflow-definition-editor`, `-definition-list`, `-instance-list`, `-instance-viewer`, and `elsa-backend-provider`. This needs a bearer token or API key in the browser ([custom-elements guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/studio/integration/custom-elements.md)), which conflicts with ADR-0025 (tokens stay on the server). A React port, [`elsa-studio-react`](https://github.com/elsa-workflows/elsa-studio-react), was created in October 2026; it has 2 stars, no license file and no releases, so do not use it.
- Under ADR-0026, Studio runs **standalone** (Blazor Server), outside production, which avoids both problems.

### 7. Restricting Studio to saving Drafts only (ADR-0026)

**Yes, enforced server-side by permission.** Since the `{resource}:{verb}` permission model (after 3.8.0-rc2), publishing has its own permission:

- `POST /workflow-definitions` (save) requires `workflows/definitions:write`. If the request sets `publish: true`, the endpoint additionally checks `workflows/definitions:publish` (`Post/Endpoint.cs`).
- `POST /workflow-definitions/{id}/publish` and `/bulk-actions/publish/...` require `workflows/definitions:publish` (`Publish/Endpoint.cs`, `BulkPublish/Endpoint.cs`). Retract needs `workflows/definitions:retract`.
- Permission names come from the [HTTP endpoint security guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/security/http-endpoint-security.md) and the [permissions guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/authentication/permissions.md).
- Grant Creators `workflows/definitions:view` and `:write` plus the designer descriptor permissions, but **not** `:publish` or `:retract`. Studio 3.8.4+ also hides actions by permission ([elsa-studio#1076](https://github.com/elsa-workflows/elsa-studio/pull/1076)), but the server check is what counts.
- Handing a Draft to the release process: `GET /workflow-definitions/{id}/export` returns the draft JSON. The platform stores it in the Application Package, and in production imports it (always as a draft) and publishes it with a platform service identity that holds `:publish`.
- Still to verify in the spike: that `ImportFiles`, `UpdateReferences`, `Dispatch`/`Execute` (which run definitions in dev/test) and the Alterations module have no publish side effect.

### 8. Studio behind Keycloak OIDC

**Yes, documented.** There are two routes:

- **Direct OIDC**: Studio's OpenIdConnect module; Blazor Server callbacks are `/signin-oidc` and `/signout-callback-oidc` ([direct OIDC guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/authentication/direct-openid-connect.md)).
- **External Authentication broker**, released in 3.8.0, with a [Keycloak walkthrough](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/authentication/external-authentication/keycloak.md).

Elsa authorizes the **`permissions` claim**, not ASP.NET roles. A Keycloak role does not grant Elsa permissions by itself, so either add a Keycloak mapper that emits `permissions` or map roles to permissions in the Elsa host. That mapping is where Creator, Reviewer and Admin turn into Elsa permissions (ADR-0015).

### 9. HTTP activities and disabling public routing

- `HttpEndpoint` routes are served by Elsa's HTTP workflows middleware under a base path (default `/workflows`). `Authorize` **defaults to false**, so endpoints are public unless set otherwise. The Elsa management API under `/elsa/api` is secured separately ([HTTP endpoint security guide](https://github.com/elsa-workflows/elsa-gitbook/blob/main/guides/security/http-endpoint-security.md)).
- For EGX, runtime Endpoints go through the platform dispatcher (ADRs 0008, 0019, 0030), not Elsa. **Do not enable Elsa's HTTP module or middleware** in the platform or worker hosts, and leave `HttpEndpoint` and `WriteHttpResponse` out of the activity set Creators see. Unverified: whether the descriptor list can be filtered per host without removing the module. Spike it, and otherwise block it with a publish-time lint on import.

## Risks

1. **Bus factor and churn** (high). Elsa is effectively one maintainer plus AI agents; there are package renames and breaking permission changes between minors. Mitigation: pin exact versions, upgrade deliberately once or twice a year, keep Elsa behind ADR-0013's small seam, and budget for upgrade work.
2. **ADR-0013 single transaction rests on ambient-scope behaviour** (medium). It works only with sequential same-connection-string connections, and fails on Linux if escalated. Mitigation: a Phase 0 spike with a negative test that fails the build if escalation happens; keep the outbox fallback designed.
3. **Clustered-mode maturity** (medium). Elsa's own roadmap lists bookmark races, duplicate dispatch, timer reliability and recovery as open. Mitigation: Quartz clustered on PostgreSQL, PostgreSQL advisory locks, idempotent Activities (ADR-0040), and a two-node soak test in Phase 0.
4. **New infrastructure for cache invalidation** (medium). RabbitMQ or Proto.Actor may be needed for multi-node definition caches. Decide in the spike.
5. **Workflow code expressions run with worker privileges** (known, accepted in ADR-0026). Elsa ROADMAP item [#7096](https://github.com/elsa-workflows/elsa-core/issues/7096) confirms that script trust boundaries are still being documented.
6. **Default credentials and public endpoints.** The reference images ship `admin/password` and a committed JWT key. `HttpEndpoint` is anonymous by default. Hardening checklist: disable Elsa Identity's default admin, inject the signing key as a secret, and turn the HTTP module off.

## Showstoppers

None found.

## Effect on accepted ADRs

- **ADR-0026: not reopened.** Draft-only is enforceable through `workflows/definitions:publish`, and Drafts can be exported as JSON.
- **ADR-0013: at risk until the spike.** Enlisting is feasible only through an ambient `TransactionScope`; whether `IBookmarkQueue.EnqueueAsync` resumes inline is unverified. If the spike fails, the ADR's own fallback applies, so no new ADR is needed.
- **ADR-0033: holds**, but needs Quartz clustering and possibly a message broker (RabbitMQ) for cache invalidation. If a broker is added, record it in a new ADR, since it adds an operated component on top of ADR-0001 and ADR-0010.
- **ADR-0002, 0006, 0035: consistent.** Postgres in its own schema, version-pinned instances, and draft import in production all match.
- **Note:** Elsa now ships its own `Elsa.UserTasks`. ADR-0013 implies it stays disabled. Consider adding that line to the ADR or the glossary.
