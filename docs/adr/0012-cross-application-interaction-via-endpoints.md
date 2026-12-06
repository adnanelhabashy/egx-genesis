---
status: accepted
---

# Applications interact only through published Endpoints

An Application never reads another Application's data, calls its Workflows directly or shares its Definitions. A process that spans Applications (e.g. HR onboarding requesting IT access) calls the other Application's published Endpoints under a Service Identity (ADR-0032), subject to the same Endpoint authorization as any external client. This keeps each Application independently publishable and rollback-able against a versioned contract, and leaves one cross-application attack surface to secure and test. Explicit cross-application grants (shared Workflows, Data Models or templates) are deferred to a Future capability.

The cross-application Task Inbox shows a Human Task only to a user who is both its current assignee and a current member of the task's Application.

## Consequences

Any cross-application process in the MVP requires the Dynamic API Engine to be in the MVP.
