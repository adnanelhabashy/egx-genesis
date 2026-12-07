---
status: accepted
---

# Hosts learn about a new Release by direct refresh, not a message broker

Publish's final step calls an internal "refresh Release" Endpoint on every host listed in configuration and reports success only when all hosts confirm. Each host then clears and reloads Elsa workflow definitions and its own caches (Release registry, Dynamic API routes, Rules, Forms). A host that is down reloads from the database on start-up, and every host also checks the active Release number every 30 seconds as a safety net.

Publishing in production is rare and deliberate (ADR-0035), so a confirmed direct refresh is simpler and stronger than a broker, and adds no component to run (ADR-0044).

## Considered Options

- RabbitMQ (Elsa's standard distributed cache path): another highly available component to install, secure and operate.
- PostgreSQL LISTEN/NOTIFY: custom Elsa integration, and notifications are lost while a host is disconnected.

## Consequences

Elsa must be configured with a cache-invalidation hook the refresh Endpoint can call (verify in Phase 0). The refresh Endpoint is internal-only, reachable from the platform network and authenticated as a Service Identity.

## Phase 0 P3 result

The cache-invalidation hook this ADR needs **exists and works**; the refresh Endpoint will call, on each host: `IWorkflowDefinitionCacheManager.EvictWorkflowDefinitionAsync(definitionId)` plus `ICacheManager.TriggerTokenAsync(typeof(CachingWorkflowDefinitionStore).FullName)` — Elsa 3.7.1 caches definitions in two layers (a per-definition service cache and a filter-keyed store cache), and only the combination clears both. P3 verified that existing caches on both workers kept using the previous published Workflow Version after a new one was imported. After the hook ran, new Workflow Instances used the new Version on both workers and an existing Workflow Instance remained pinned to its original Version. A single-node's own writes already invalidate that node through Elsa's notifications; the Endpoint closes the gap for the other hosts. [Issue #45](https://github.com/adnanelhabashy/egx-genesis/issues/45)

## Research

- [elsa-fit](../research/elsa-fit.md)
