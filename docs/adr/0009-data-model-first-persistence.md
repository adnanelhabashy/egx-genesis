---
status: proposed
---

# Data-model-first persistence for Business Records

Durable Business Records live in typed relational tables generated from published Data Models, not from individual Forms. Forms, Workflows, Endpoints and Grids bind to Entities through explicit mappings, so five approval Forms on one request share one table. Schema changes go through a reviewable diff, approval and a restricted migration identity; destructive changes are never silent. Pending stakeholder approval and validation with a representative EGX pilot (spec §23.1). Source: spec §15.4.

## Consequences

The Data Model designer, migration compiler, model-to-form bindings and permission-aware data service are custom work; neither Form.io nor Elsa provides them.
