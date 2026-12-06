---
status: accepted
---

# Elsa is the workflow engine and alone advances Workflow graphs

Elsa Workflows is EGX Genesis's workflow engine. It is the only component that advances a Workflow graph; the platform never runs a competing graph runtime. Elsa persists to the platform's PostgreSQL. Workflows are designed in Elsa Studio (ADR-0026). Building our own durable executor and adopting another engine (Temporal, Camunda, Dapr Workflow) were rejected; the owner chose Elsa directly, without waiting for the alternatives research. Ownership of Human Tasks is decided in ADR-0013. Exact Elsa version and APIs are verified in Phase 0 (architecture spec §7, P1–P3). Source: v0.3 spec §6.1, §6.3, §15.1.

## Research

- [elsa-fit](../research/elsa-fit.md)
