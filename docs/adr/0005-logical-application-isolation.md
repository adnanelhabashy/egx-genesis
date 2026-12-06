---
status: accepted
---

# Application isolation: application_id with row-level security, Managed Tables in per-Application schemas

Applications share one PostgreSQL database with two independent safety layers:

- **Shared tables** (Record Store, Human Tasks, audit, Releases and other platform tables) carry `application_id`. Records and other modules always filter by it, **and** PostgreSQL row-level security refuses rows from other Applications. Each transaction declares its Application with `SET LOCAL`, which works with connection pooling.
- **Managed Tables** are generated inside a per-Application schema (e.g. `app_hr.purchase_request`) **and** carry `application_id` with the same RLS policy, so a wrong schema name in code still returns nothing from another Application.

A forgotten filter in code therefore returns nothing from another Application instead of leaking it. Scope also goes into cache keys, messages and object-storage prefixes (v0.3 spec §13.2).

## Considered Options

- Code-only filtering: one forgotten filter leaks data across Applications.
- Schema per Application for everything: cross-application queries (Task Inbox) and the shared Record Store become painful.
- Database or infrastructure per Application: kept as the path if unrelated organisations ever need stronger isolation (a Future capability).

## Consequences

Every runtime database call runs inside a transaction (`SET LOCAL` is ignored outside one); RLS policies deny access when the Application setting is missing; tables are owned by the migration role and use `FORCE ROW LEVEL SECURITY`; the runtime role owns nothing and must not bypass RLS (no superuser or `BYPASSRLS`), and isolation needs explicit negative tests (Phase 0 test P6, AC-01). The cross-application Task Inbox query runs under a deliberate, audited policy that only returns tasks allowed by ADR-0012.

## Research

- [schema-migrations](../research/schema-migrations.md)
