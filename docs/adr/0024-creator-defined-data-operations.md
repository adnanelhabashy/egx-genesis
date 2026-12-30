---
status: accepted
---

# Admins own Data Sources; Creators define Data Operations used directly in Workflows

The Admin registers each **Data Source** (e.g. an Oracle database or an internal API): connection, credentials as Secret References, the least-privilege account, an allowed-host list for APIs, and a **read-only** or **read-write** mode.

Creators define **Data Operations** inside their Application against those Data Sources:

- SQL is parameterized only (`WHERE emp_id = :employeeId`); string concatenation of values is rejected.
- API calls choose a method and path on the Data Source's allowed host.
- Inputs and outputs are typed; outputs become Workflow variables usable in Conditions and Rules.
- Timeouts and maximum row counts are enforced by the platform.
- A Test action runs the operation against a non-production Data Source.
- A Data Operation is a Definition, so a Reviewer reviews it before Publish.

In a Workflow, the Creator drags a "Run Data Operation" Activity, picks the operation and maps its inputs with dropdowns.

## Considered Options

- Admin defines every Data Operation: safe, but Creators wait on the Admin for each new query.
- Creators write free SQL or API calls inside Activities: easiest, but unrestricted SQL with injection, size and write risks.

## MVP Connectors

REST, Oracle, SQL Server, PostgreSQL and SMTP (for notifications). SOAP, Kafka/message queues, inbound webhooks and Oracle stored procedures are Future, to be pulled into the MVP only if a pilot Workflow needs them (not yet confirmed either way).

## Consequences

The account behind a Data Source is the real safety limit: read-only Data Sources must use database accounts that cannot write. Write operations against external systems follow the idempotency rules (no automatic retry of non-idempotent writes).

## Amendment (2026-12-11)

Lookups are read-only Data Operations exposed as Form options. An External Lookup is allowed only when the Data Operation is marked `external`, is rate-limited per user and cached for 5 minutes for display; submit always re-checks the value against the source and fails closed on an outage. The chosen label is snapshotted into the Submission. Using an Entity as a Lookup source is post-MVP. Dependent Lookups pass their parent value as a normal typed input.

## Amendment (2026-12-29)

A Data Source's kind may be the key of a connector Code Plugin enabled for its Application (ADR-0056, #468). A Data Operation on it has the kind `plugin` and never names the plugin: the Admin's Data Source decides. The platform checks enablement when the source is created, at Publish and before every run, enforces the timeout and row cap, and gives the plugin only its own Data Source's Secret Reference. Plugin sources take no settings until the Plugin Manifest can declare them.
