---
status: proposed
---

# Elsa owns workflow execution; the platform stores projections

Elsa Workflows is the only component that advances a Workflow graph and owns its native execution persistence. The platform stores its own Application, Human Task and Business Record projections with references to Elsa, and never runs a competing graph runtime. The visual designer (React Flow) is a custom UI whose graphs are translated into Elsa definitions. Building our own durable executor was rejected as the largest avoidable risk; the cost is a translation layer and a reconciliation boundary between the two stores. Exact Elsa version, bookmark and persistence APIs are validated in Phase 0. Source: spec §6.1, §6.3, §15.1.
