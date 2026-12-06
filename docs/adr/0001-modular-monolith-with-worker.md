---
status: accepted
---

# Modular .NET backend with a separate worker; eight deep modules; one path to Business Records

The platform is one modular .NET backend plus a separate background worker process, not a service per module. Two developers cannot afford microservice operations on-prem; module seams are kept clean so a hot spot can be split out later once measured. Each module owns its own PostgreSQL schema and is reached only through its interface.

| Module | Hides | Interface (indicative) |
|---|---|---|
| Applications | Drafts, Versions, Release manifests, Publish, Rollback, domains, Themes | `SaveDraft`, `Publish`, `Rollback`, `ResolveActiveRelease` |
| Access | Keycloak claims, Membership, Application Roles, Creator/Reviewer/Admin, Partner scoping | `Can(actor, action, resource)`, `ScopeFilter(actor, entity)` |
| Records | Data Models, both Storage Modes, validation, migrations, Retired Fields | `Execute(operation, actor, input)`, `Query(entity, actor, query)` |
| Workflows | Elsa, bookmarks, Human Tasks, Assignment, Task Inbox, the narrow completion transaction | `Start`, `CompleteTask`, `Inbox(actor)` |
| Rules | .NET Rule evaluator and parity tests | `Evaluate(rule, context)` |
| Integrations | Data Sources, Connectors, Secret References, egress allowlist | `Invoke(dataOperation, input)` |
| Endpoints | Route registry, gateway, idempotency, OpenAPI | `Dispatch(request)` |
| Audit & Outbox | Append-only audit, outbox delivery | `Record(event)`, `Enqueue(message)` |

**Records is the only path to Business Records.** Forms, Workflows and Endpoints read and write through `Records.Execute` and `Records.Query`; no other module touches business tables. Validation (ADR-0017), permissions, Partner scoping (ADR-0022) and both Storage Modes (ADR-0009) are therefore enforced in one place.

## Consequences

Module schemas and the single-path rule should be enforced mechanically (separate database roles or schema grants per module, plus architecture tests), not by convention alone. Interfaces above are indicative and are refined on their own tickets.
