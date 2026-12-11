---
status: accepted
---

# Dynamic API through a metadata dispatcher, not code generation

Application Endpoints (including Step Endpoints, ADR-0030) are served under one fixed catch-all route, `/api/runtime/{appSlug}/v{major}/...`. A dispatcher looks up the active Release's route table, then authenticates, authorises, validates, maps and dispatches to Elsa or `Records`. Endpoints never call a Data Operation directly; to expose an external query, a Creator wraps it in a Workflow, so retries, Incidents (ADR-0040) and audit stay on one path. No C# source, controllers or assemblies are generated and no restart is needed on Publish; hosts refresh their route tables via ADR-0045.

- **OpenAPI 3.1** is generated once per Release at Publish with `Microsoft.OpenApi` (MIT), stored with the immutable Release and served with a locally bundled Swagger UI.
- **Validation** reuses the server-side validators already generated for Forms and Data Models (ADR-0017). A JSON Schema library (Corvus, Apache-2.0) is added only if external schema import is in scope; JsonSchema.Net is excluded because its packages carry a maintenance fee.
- **Idempotency** records live in PostgreSQL. Reusing an Idempotency-Key with a different payload returns **422 Unprocessable Content** (IETF idempotency draft); **409 Conflict** is reserved for genuine state conflicts such as a stale Human Task revision.
- **Asynchronous Endpoints** (MVP): an Endpoint may be marked asynchronous. It returns `202 Accepted` with an **Execution** id and a status URL; the Execution records the request, state and final outcome durably, and only the caller (or an Admin) can read it. Callbacks to the caller stay Future.
- Errors are RFC 9457 Problem Details with a correlation id.
- Rate limits follow ADR-0042.

## Considered Options

- Custom ASP.NET Core `EndpointDataSource` with change tokens: rebuilds every Application's routes on each publish and still gets no automatic OpenAPI.
- Elsa's own HTTP routing as the public boundary: security, versioning and documentation must stay platform-owned.

## Phase 0 P8 result

**PASS** ([issue #49](https://github.com/adnanelhabashy/egx-genesis/issues/49)). The catch-all dispatcher serves a newly published route on two hosts without restart (ADR-0045 refresh); OpenAPI 3.1 (`3.1.1`) is generated at Publish; 422 on key reuse with a different payload. Phase 4 follow-ups (JCS canonical fingerprint, `text` response storage, TemplateMatcher) are in #86 and #87. No change to this decision. [Results](../research/dynamic-api-dispatcher.md)

## Research

- [runtime-endpoints](../research/runtime-endpoints.md)

## Amendment (2026-12-11)

An async Endpoint re-checks the caller when its Execution runs: the worker rebuilds the principal from `caller_kind`/`caller_id`, resolves Application Roles and Partner, and runs under the caller's `partner_mode`/`partner_id`, never `internal`. A caller who lost the role ends the Execution as `Failed(forbidden)`. Background work never gains more rights than the person who asked for it.
