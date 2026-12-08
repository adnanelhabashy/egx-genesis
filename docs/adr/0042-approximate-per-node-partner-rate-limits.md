---
status: accepted
---

# Per-Partner rate limits are approximate: quota split across nodes

ASP.NET Core's built-in rate limiter counts per node, so with two or more nodes (ADR-0033) a configured limit multiplies. Each node therefore enforces the Partner's quota divided by the number of nodes, and the gateway adds coarse per-IP limits as a flood guard. When a node is down a Partner briefly gets a reduced quota, which is acceptable: limits protect the platform from runaway integrations, they are not billing.

## Considered Options

- Exact limits via a shared counter in Valkey or PostgreSQL: adds a component or per-request database load.
- Gateway-only limits: NGINX cannot read the Partner identity from our tokens without extra modules, so it can only limit by IP.

## Phase 0 P8 result

**PASS** ([issue #49](https://github.com/adnanelhabashy/egx-genesis/issues/49)). A node rejects with 429 + `Retry-After` past its window while the other node keeps serving the same caller. No change to this decision. [Results](../research/dynamic-api-dispatcher.md)

## Research

- [runtime-endpoints](../research/runtime-endpoints.md)
