# P8 result: Dynamic API dispatcher on two hosts

Research doc for issue #49 (gate P8, spec §7). Proves the catch-all dispatcher design of
ADR-0008 with the ADR-0045 direct refresh, ADR-0031 token revocation and ADR-0042 per-node
rate limits. **Verdict: PASS.** Code: `src/EgxGenesis.Api.Tests/Spikes/DynamicApiSpike.cs`
and `DynamicApiDispatcherTests.cs`.

## 1. What was built

A spike harness, not the product. One PostgreSQL schema (`app_p8`) holds immutable Releases
(route table + generated OpenAPI document), the idempotency records, the Personal API Token
status rows and a stub dispatch log. Each "host" is an independent in-process Kestrel server
on loopback with its own in-memory snapshot; a publish writes a new Release row and then calls
each host's internal refresh Endpoint (authenticated with a throwaway Service Identity stub),
which reloads and atomically swaps its snapshot. The dispatcher is one catch-all route
(`/api/runtime/{appSlug}/v{major}/{**path}`): snapshot lookup (503 when none), template match
(404 identical for unknown path or forbidden scope, ADR-0022), bearer-token check against the
cached user status, per-node fixed-window rate limit partitioned by token hash, idempotency,
then a stub dispatch that logs the call.

## 2. Acceptance criteria → evidence

| Criterion | Test | Result |
|---|---|---|
| Publish adds a route on both hosts without restart | `Publish_adds_a_route_on_both_hosts_without_restart` | PASS — second release serves on both hosts after refresh only; pre-existing route keeps answering; unknown path 404, unknown Application 503 |
| OpenAPI 3.1 generated at publish, bundled Swagger UI | `Openapi_31_document_is_generated_at_publish_and_swagger_ui_is_bundled` | PASS — stored document served per Release; UI HTML references only local `swagger-ui.*` assets (fetched with 200), no CDN URLs |
| Same key + different payload returns 422 | `Same_key_with_different_payload_returns_422_and_same_payload_replays` | PASS — key claim, dispatch and stored response commit in one transaction; same key + same payload replays the stored response without a second dispatch; different payload → 422 `application/problem+json`; missing key → 400; in-progress → 409 (IETF draft) |
| Disabled user's token stops working within 5 minutes | `Disabled_users_token_stops_working_within_the_cache_ttl_bound` | PASS — cached "enabled" verdict honoured only until the TTL, every call after revalidates; rejection measured within the TTL bound. The test uses a 2 s TTL in place of the 5-minute production bound and asserts `ProductionTokenCacheTtl ≤ 5 min`; what is proven is the revalidation path and the bound, not wall-clock minutes |
| Per-node rate limit enforced | `Per_node_rate_limit_rejects_with_429_and_retry_after_without_affecting_the_other_host` | PASS — sixth call inside a 5-permit window → 429 with `Retry-After`; the other node still serves the same caller (independent counters, ADR-0042) |
| Revocation failure is a blocker | — | Not triggered; revocation passes |

## 3. Findings that change the design notes

- **Microsoft.OpenApi 2.13.1 emits OpenAPI `3.1.1`**, the errata revision of 3.1, not
  literal `3.1.0`. Still the OpenAPI 3.1 line; the Phase 4 generator should not assert
  equality with `3.1.0`. The 2.x API surface also moved: no `Microsoft.OpenApi.Models`
  namespace, no `OperationType` enum (`AddOperation(HttpMethod, …)` instead), no
  `document.Serialize(version, format)` (use `SerializeAsV31`/`SerializeAsV3` with an
  `OpenApiJsonWriter`), and `OpenApiPathItem.Operations` is no longer settable directly.
- **Npgsql 10 removed `NpgsqlDataSource.BeginTransactionAsync`** — open a connection
  explicitly. Commands created from a `DbDataSource` reject any `Transaction` access
  (`NotSupportedException`); only commands created from an enlisted connection may set it.
- A **reader must be disposed before the transaction commits** on the same connection
  (`NpgsqlOperationInProgressException` otherwise). The Phase 4 idempotency path must scope
  readers strictly.
- **jsonb normalizes whitespace**: a stored response replayed from a jsonb column is not
  byte-identical to the original. Replays must be compared semantically (or the response
  stored as `text`). The dispatcher already writes `application/problem+json` for replayed
  error statuses; the content type is not part of the stored row.
- **`PartitionedRateLimiter` has no synchronous `Acquire`** in .NET 10 — only
  `AttemptAcquire`/`AcquireAsync`, and the convenience factory takes
  `Func<TResource, RateLimitPartition<TKey>>` (via `RateLimitPartition.GetFixedWindowLimiter`).
- `app.Map(pattern, handler)` on `WebApplication` does **literal prefix branching**, not
  route-template matching; the dispatcher needs `MapMethods` (or a route-handler overload)
  for `{appSlug}`/`{**path}` values to bind.
- The catch-all + dictionary-snapshot dispatcher is comfortably fast enough at spike scale
  (lookup is O(routes-per-Application)); the 50×50 benchmark from the research doc remains
  open below.

## 4. Still open (unchanged by this spike)

- Keycloak integration is simulated: the token-status table stands in for the Keycloak-fed
  cache and event listener (ADR-0031). The 5-minute worst case also assumes the listener push;
  this spike proves only the platform-side cache bound and revalidation.
- The 30-second active-Release safety-net poll and start-up reload from the database
  (ADR-0045) are not exercised; only the confirmed direct refresh is.
- The idempotency fingerprint is the SHA-256 of the re-serialized JSON — property-order
  differences fingerprint differently. Phase 4 must canonicalize (JCS) before hashing.
  Retention/cleanup of `endpoint_idempotency` rows is also Phase 4.
- Validation from the typed Data Model and Form constraints (ADR-0017), asynchronous
  Endpoints with Executions, and dispatch to real Elsa/Records are not part of this gate.
- The dispatcher lookup benchmark at 50 Applications × 50 Endpoints (research doc §"Open
  items") and LISTEN/NOTIFY reconnect behaviour across failover are still unverified.
- Rate limits are per-node by design (ADR-0042); the quota÷node-count split named in the
  ADR is deployment-time configuration math, not dispatcher logic — the spike proves
  per-node enforcement and independence. Exact per-Partner quotas at the gateway remain an
  ops decision (research doc §4).
- `RouteDef` carries the HTTP method as a string that is switched on in three places, and
  the idempotency key fields travel as separate parameters. Phase 4 should hold an
  `HttpMethod` and introduce a small key record; left as-is in the throwaway spike.
- The throwaway `egx-p8-dev-only` Service Identity stub is a loopback-only test credential,
  not a committed secret; future secret scanners should whitelist it by that name.
