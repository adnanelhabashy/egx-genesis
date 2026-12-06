# Runtime Endpoints and OpenAPI in ASP.NET Core (.NET 10)

Research for issue #7. Researched 2026-12-06 against primary sources (Microsoft Learn, `dotnet/aspnetcore` and `dotnet/yarp` source, library repositories, IETF/RFC, PostgreSQL docs). No code was written or benchmarked. Items marked **[unverified]** need a Phase 0 proof of concept (spec POC-11, POC-12).

Context: ADR-0008 (dispatcher, *proposed*), ADR-0006 (immutable Releases), ADR-0019 (per-partner throttling), ADR-0022 (Partner scoping, 404 not 403), ADR-0030 (Step Endpoints, idempotent), ADR-0031 (Personal API Tokens), ADR-0033 (two or more application nodes), ADR-0010 (offline, permissive licenses), spec §16.2.

## Recommendation in one paragraph

Keep ADR-0008: one fixed catch-all route (`/api/runtime/{appSlug}/v{major}/{**path}`) feeding a platform dispatcher that resolves the request against an immutable, per-Release route snapshot. A custom `EndpointDataSource` buys almost nothing here: ASP.NET Core rebuilds the *whole* matcher on every change, and the built-in OpenAPI generator still won't describe the endpoints. Generate each Release's OpenAPI 3.1 document at Publish with `Microsoft.OpenApi` and store it with the Release. Serve it with the embedded Swagger UI (Swashbuckle.AspNetCore.SwaggerUI). Validate requests with validators generated from the typed Data Model and Form constraints (ADR-0017). Use a JSON Schema library only if schema import (spec §16.2.2) stays in scope; then pick Corvus (Apache-2.0), not JsonSchema.Net (maintenance-fee EULA). Build idempotency yourself in PostgreSQL, because ASP.NET Core has none built in. Use `AddProblemDetails` for RFC 9457 errors. The built-in rate limiter counts per node, so per-partner quotas must be enforced at the Endpoint gateway or in a shared store.

## 1. Catch-all dispatcher vs custom `EndpointDataSource`

### How dynamic endpoints work in ASP.NET Core

- A data source signals changes through `GetChangeToken()`. YARP's `ProxyConfigManager` is the reference implementation of a live-reloading data source. It is `internal sealed class ProxyConfigManager : EndpointDataSource`. On reload it publishes a new endpoint list, swaps in a new `CancellationChangeToken`, then cancels the old token source. ([yarp ProxyConfigManager.cs](https://github.com/dotnet/yarp/blob/main/src/ReverseProxy/Management/ProxyConfigManager.cs))
- The router reacts by **rebuilding the entire matcher**. `DataSourceDependentMatcher` wraps a `DataSourceDependentCache<Matcher>`. On each change token callback, it creates a new builder, adds every `RouteEndpoint` from the complete `Endpoints` list, and calls `builder.Build()`. The swap is a field assignment under a lock, so readers keep the old matcher until the new one is ready. Nothing is updated incrementally. ([DataSourceDependentMatcher.cs](https://github.com/dotnet/aspnetcore/blob/main/src/Http/Routing/src/Matching/DataSourceDependentMatcher.cs), [DataSourceDependentCache.cs](https://github.com/dotnet/aspnetcore/blob/main/src/Http/Routing/src/DataSourceDependentCache.cs))
- Other framework caches are keyed by `Endpoint` and wiped on the same signal. For example, `AuthorizationPolicyCache` is a `DataSourceDependentCache<ConcurrentDictionary<Endpoint, AuthorizationPolicy>>`. ([AuthorizationPolicyCache.cs](https://github.com/dotnet/aspnetcore/blob/main/src/Security/Authorization/Policy/src/AuthorizationPolicyCache.cs))
- Matcher cost: "route matching time is dependent only on the length of the path… not the number of routes". Thousands of routes with parameters in early segments can produce many `DfaNode` instances, slow first requests, and high memory use. ([Routing, Learn](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/routing?view=aspnetcore-10.0)) Runtime routes have the shape `/{appSlug}/v{major}/...`, which puts a parameter in an early segment. That is the pattern Learn warns about.
- Catch-all `{**path}` parameters are "the least specific" and "can also match the empty string". (same page)

### Comparison

| Concern | Catch-all dispatcher (ADR-0008) | Custom `EndpointDataSource` + change token |
|---|---|---|
| Publish without restart | Swap an immutable snapshot per Application. Other Applications are untouched. | Supported (YARP pattern), but every Publish rebuilds the global matcher for **all** Applications and flushes endpoint-keyed caches. |
| Authentication | `RequireAuthorization()` on the single route covers it (all callers authenticated, ADR-0019). | Same. |
| Authorization | Imperative: call `IAuthorizationService.AuthorizeAsync(user, resource, requirement)` from the dispatcher (resource-based authorization). The rules (App Role, Partner scoping, Step Endpoint person-only) need record and Release context anyway, so declarative endpoint policies wouldn't cover them. | Can attach `AuthorizeAttribute`/policy metadata per endpoint, but the record-level checks (ADR-0022, ADR-0030) still need imperative code. |
| Rate limiting | Middleware runs before the dispatcher has resolved the Endpoint. Either resolve the route in a small middleware placed before `UseRateLimiter` and partition on (app, endpoint, caller), or call `System.Threading.RateLimiting` limiters directly from the dispatcher. | Native `RequireRateLimiting(policy)` metadata per endpoint. The policies themselves must still be registered in DI at startup, and per-Release dynamic limits need a custom partitioned policy either way. |
| OpenAPI | Not described by ApiExplorer, so generate the document yourself (see §2). | **Also not described.** `EndpointMetadataApiDescriptionProvider` skips any endpoint without `MethodInfo` and `IHttpMethodMetadata` metadata ([source](https://github.com/dotnet/aspnetcore/blob/main/src/Mvc/Mvc.ApiExplorer/src/EndpointMetadataApiDescriptionProvider.cs)). A dynamic endpoint with a shared `RequestDelegate` has no `MethodInfo`, so you get no free OpenAPI. |
| Route conflicts | Registry detects collisions at Publish, as the spec requires (§16.2.3). | Collisions surface as `AmbiguousMatchException` at request time unless the same Publish-time registry check exists. You need the registry either way. |
| Isolation | Snapshot keyed by `application_id` + major version (the Application scope invariant). | One global route table shared across Applications. A pathological route set in one Application slows matching for all. |
| Hot-path performance | Dictionary lookup on (app, major, method), then a match over that Application's templates (can reuse `Microsoft.AspNetCore.Routing.Template.TemplateMatcher`). Expected negligible next to DB and Elsa calls. **[unverified]** | DFA match, which is very fast. Rebuild cost grows with total endpoints across all Applications. **[unverified]** |

**Verdict.** The dispatcher meets every requirement. The custom `EndpointDataSource` only adds native per-endpoint rate limiting and authorization metadata, and it costs a global rebuild on every Publish without solving OpenAPI. ADR-0008's fallback clause can stay as written. Phase 0 should benchmark dispatcher lookup and matcher rebuild with roughly 50 Applications × 50 Endpoints **[unverified]**.

### Multi-replica cache convergence (ADR-0033: two or more nodes)

The spec requires registry caches keyed by release revision, with all replicas converging and requests rejected when a replica has no valid active configuration (§16.2.3). A design that fits the stack:

1. The active Release pointer per Application lives in PostgreSQL. The Publish transaction updates it and runs `NOTIFY runtime_release, '<application_id>:<revision>'`. Notifications are "not delivered until and unless the transaction is committed", and delivery follows commit order. The payload must stay under 8000 bytes, so send only keys. ([PostgreSQL NOTIFY](https://www.postgresql.org/docs/current/sql-notify.html))
2. Each node runs `LISTEN` on a dedicated connection and reloads that Application's snapshot, then swaps it atomically (the same pattern as `DataSourceDependentCache`).
3. NOTIFY is a wake-up signal only. The NOTIFY page doesn't define what happens to a session that was disconnected, and a Patroni failover drops the LISTEN connection. So on every (re)connect, compare all active revisions against the snapshot, and also poll on a short interval. **[unverified: Npgsql reconnect behaviour; behaviour across Patroni failover]**
4. Requests carry the revision they resolved against, for audit and pinning (ADR-0006). If a node can't load a revision, it returns 503 Problem Details instead of serving stale routes.

## 2. OpenAPI 3.1 generation and offline UI

### Generators

| Package | Status (2026-12) | License | Fit |
|---|---|---|---|
| `Microsoft.AspNetCore.OpenApi` | Built in. Generates **OpenAPI 3.1 by default in .NET 10** (3.2 in .NET 11) and JSON Schema 2020-12. Document transformers. The document "is regenerated every time a request to the OpenAPI endpoint is sent". `IOpenApiDocumentProvider` new in .NET 10. ([Learn](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-10.0), [using docs](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/using-openapi-documents?view=aspnetcore-10.0)) | MIT | Fits the platform's static APIs (management, status). Doesn't see runtime Endpoints because it is driven by ApiExplorer (see §1). |
| `Microsoft.OpenApi` (OpenAPI.NET) | Object model + reader/writer. 2.x adds 3.1 and 3.x adds 3.2, per the Swashbuckle README. Latest GitHub release tag v2.13.1 (2026-11-16). ([repo](https://github.com/microsoft/OpenAPI.NET)) | MIT | **Recommended for runtime Endpoints.** Build an `OpenApiDocument` from Release metadata and serialize it as 3.1. Version-specific serializer method names **[unverified]**. |
| Swashbuckle.AspNetCore | Active. v10 moved to Microsoft.OpenApi 2.x for 3.1. v11 (v11.0.1, 2026-11-12) moved to 3.x for 3.2 and dropped .NET 8/9. ([repo](https://github.com/domaindrivendev/Swashbuckle.AspNetCore)) | MIT | Generator not needed. Its **SwaggerUI** package is useful (below). |
| NSwag | Active (v14.8.0, 2026-11-11). OpenAPI 3.1 support has **no maintainer statement**: [discussion #4599](https://github.com/RicoSuter/NSwag/discussions/4599) is unanswered. | MIT | Not recommended. |

**Design.** At Publish, generate one OpenAPI 3.1 document per Application, major version and Release from the same metadata that drives the dispatcher. Store it immutably with the Release (ADR-0006) and serve the stored JSON. This avoids regenerating the document on every request, gives each Release a downloadable versioned spec (§16.2.6), and keeps replicas identical. Response shapes such as Problem Details, 202 + Execution, and 409/422 come from shared component schemas. Visibility: gate the per-Application document by Application membership. If the spec's "only show definitions permitted to the viewer" must work per operation, filter paths at serve time. Either way, visibility is not authorization.

### Offline UI

- **Swagger UI via `Swashbuckle.AspNetCore.SwaggerUI`**: "Exposes an embedded version of swagger-ui", so the assets ship inside the NuGet package. `UseSwaggerUI(o => o.SwaggerEndpoint(url, name))` works with any stored document URL ([Learn](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/using-openapi-documents?view=aspnetcore-10.0)). Licenses: swagger-ui Apache-2.0 (v5.36.0), Swashbuckle MIT. **Best fit for ADR-0010.**
- **Scalar (`Scalar.AspNetCore`, MIT)**: "Scalar uses local assets by default", and the current docs say it uses the system font stack and loads no fonts. Optional features call out to external services: the **Agent** feature is "enabled by default on localhost" and needs a key in production, and there are remote registry documents and `WithProxy`. ([Scalar ASP.NET Core docs](https://scalar.com/products/api-references/integrations/aspnetcore)) Workable offline if those features are disabled and egress is blocked. The default "try it" proxy behaviour is **[unverified]**.
- Learn warns that OpenAPI UIs "should only be enabled in development environments". The spec wants an Application-scoped catalogue (§16.2.6), so serve the UI only on internal ingress and behind authorization, and never on the partner Endpoint gateway (ADR-0019). Partners receive the downloadable spec.

## 3. JSON Schema validators

| Library | Drafts | Runtime schemas | License | Notes |
|---|---|---|---|---|
| **Corvus.JsonSchema** (Corvus.Text.Json V5, latest 5.8.14 on 2026-12-05) | 4, 6, 7, 2019-09, 2020-12, OpenAPI 3.0/3.1 | `Corvus.Text.Json.Validator`: "validate JSON against JSON Schema at runtime with the runtime evaluator: no code generation, millisecond cold start" | Apache-2.0 | Targets .NET 10. Claims "Over 10× faster than other .NET JSON Schema validators", a vendor claim **[unverified]**. ([repo](https://github.com/corvus-dotnet/Corvus.JsonSchema)) |
| **JsonSchema.Net** (json-everything) | "drafts 6 and higher" | Yes (evaluator) | Repository MIT, **but** NuGet binaries carry an EULA under the **Open Source Maintenance Fee**: the fee "is required to be paid by all organizations or users of any library from this project who generate revenue". ([README](https://github.com/json-everything/json-everything), [OSMF](https://opensourcemaintenancefee.org/consumers/)) | EGX is a revenue-generating exchange, so this is a recurring licensing obligation. It conflicts with ADR-0010's preference for permissive licenses unless legal approves or EGX builds from source. **Avoid by default.** |
| **NJsonSchema** (v11.6.2) | README says "draft v4+". Examples use draft-04, and 2019-09/2020-12 support isn't stated | Yes | MIT | Weakest match for OpenAPI 3.1 / 2020-12. ([repo](https://github.com/RicoSuter/NJsonSchema)) |

**Do we need one at all?** ADR-0017 already requires server-side validators generated from typed Data Model and Form constraints, and Step Endpoints must reuse "the same server-side validators as that step's Form" (ADR-0030). If request validation uses those validators and JSON Schema is only *emitted* into OpenAPI, no JSON Schema validator is needed, and validation has one source of truth. A validator is needed only for the spec's "import supported JSON Schema/OpenAPI definitions" (§16.2.2). In that case use Corvus, and run its official test-suite conformance in Phase 0.

## 4. Rate limiting

- `Microsoft.AspNetCore.RateLimiting` provides fixed window, sliding window, token bucket and concurrency limiters, partitioned limiters, `CreateChained`, `OnRejected` with `Retry-After` from lease metadata, and named or global policies. `UseRateLimiter` must come after `UseRouting` when endpoint-specific policies are used. ([Learn](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit?view=aspnetcore-10.0))
- **Counters are per process**: "The rate limiting middleware keeps its counters in memory in each app instance… The effective limit is the configured limit multiplied by the number of instances… To enforce one limit across all instances, apply rate limiting at a shared layer, such as an API gateway, or write a custom rate limiter that stores its counters in a shared store." (same page)
- Learn also warns that each partition key creates and caches a limiter, so partitioning on unbounded user-controlled input can exhaust memory. Partition on authenticated identity (Partner id / token id) and Endpoint id, never on raw headers.
- **Implication:** ADR-0019 requires "per-partner throttling" and ADR-0033 runs two or more nodes. Options: (a) enforce exact quotas at the Endpoint gateway (ADR-0019/0027 already put a gateway in front); (b) accept per-node limits as approximate (limit ÷ node count); (c) write a custom `PartitionedRateLimiter` backed by PostgreSQL, which adds a DB round trip per call, or by Redis, which is a new dependency. Recommend (a) for quotas and (b) as in-process overload protection. This is a **stakeholder/ops decision**: which gateway product, and whether it can partition by authenticated token.

## 5. Idempotency

- **No first-party idempotency middleware** exists in ASP.NET Core (none in the Learn docs consulted). Output caching isn't a substitute: it is not keyed by caller and payload, and it is not durable.
- Standard in progress: [draft-ietf-httpapi-idempotency-key-header-09](https://datatracker.ietf.org/doc/draft-ietf-httpapi-idempotency-key-header/) (active, updated 2026-11-21, not yet an RFC). Header `Idempotency-Key`, a Structured Field String. The key "MUST NOT be reused with another request with a different request payload". Responses: missing key → 400, key reused with a different payload → **422**, retry while the original is in progress → **409**. Fingerprinting is optional. Keys may expire under a documented policy.
- Pattern for this platform (spec §16.2.4: scope, retention, fingerprint; transactional outbox):
  - Table `endpoint_idempotency(application_id, endpoint_key, major, caller_id, key, fingerprint, state, response_status, response_body, execution_id, created_at, expires_at)`, unique on (application_id, endpoint_key, major, caller_id, key).
  - In **the same transaction** as the Business Record write, Execution record or outbox row: `INSERT … ON CONFLICT DO NOTHING`. If the row already exists, compare the fingerprint (SHA-256 of canonical JSON of the validated input). On a match, replay the stored response, or return 409 if the original is still `in_progress`. On a mismatch, return a conflict.
  - Scope by caller so one Partner's key can never reveal or replay another's result (ADR-0022).
  - Step Endpoints (ADR-0030) also get natural idempotency from the Human Task revision check. The key still matters so a retry returns the original 200 instead of a 409 "task already completed".
- **Discrepancy to resolve:** the spec says "a key reused with a different payload returns a conflict" (409), but the IETF draft says **422**. Pick one and document it.

## 6. RFC 9457 Problem Details

- `AddProblemDetails()` registers `IProblemDetailsService`. With it, `UseExceptionHandler` and `UseStatusCodePages` produce problem responses for bodiless 4xx/5xx. `CustomizeProblemDetails` can add `traceId`/correlation id. `DefaultProblemDetailsWriter` serves `application/json`, `application/problem+json` and wildcards. ([Learn](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/error-handling-api?view=aspnetcore-10.0))
- Learn links RFC 9457 for the service but still cites RFC 7807 elsewhere. [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) obsoletes 7807 with the same core members (`type`, `title`, `status`, `detail`, `instance`) plus extensions, so the built-in `ProblemDetails` model fits.
- .NET 10 caveat: when `ThrowOnBadRequest` is on, `UseExceptionHandler` turns `BadHttpRequestException` into **500** unless the handler preserves its status code (fixed by default only in .NET 11). The dispatcher reads the body itself rather than through minimal-API binding, so map malformed JSON to 400 explicitly.
- Platform rules to encode: field-keyed `errors` for 400/422; sanitized `detail` (never exception text); correlation id; record not found **or not owned by the calling Partner** → identical 404 body (ADR-0022); `Retry-After` on 429.

## Risks to accepted ADRs

- **ADR-0019 + ADR-0033**: the built-in rate limiter can't enforce one per-partner quota across two or more nodes. This needs a gateway or a shared-store decision (§4).
- **ADR-0010**: JsonSchema.Net's maintenance-fee EULA conflicts with the permissive-license preference. Scalar is offline-safe only with optional features disabled. Swagger UI via Swashbuckle has neither problem.
- **ADR-0008 (proposed)**: the findings support it. No change is needed.

## Open items for Phase 0

1. Benchmark dispatcher lookup and `EndpointDataSource` rebuild at realistic scale.
2. Confirm LISTEN/NOTIFY reconnect behaviour through a Patroni failover.
3. Confirm the Microsoft.OpenApi version pinned by `Microsoft.AspNetCore.OpenApi` 10.x, and the 3.1 serializer API.
4. Run the Corvus runtime validator against the JSON-Schema-Test-Suite if schema import stays in the MVP.
5. Decide 409 vs 422 for an idempotency key reused with a different payload.
