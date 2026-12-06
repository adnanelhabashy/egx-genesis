---
status: accepted
---

# Any Workflow start or step action can be exposed as an Endpoint

When designing a Workflow, the Creator can enable an Endpoint for the Workflow's start and for each action of each Human Task step (Submit, Approve, Return, Reject, …), e.g. `POST …/disclosures` and `POST …/disclosures/{id}/approve`. The same Workflow can then be completed through Forms, Endpoints or a mix.

A Step Endpoint behaves exactly like the step's Form:

- the request is validated by the same server-side validators as that step's Form (ADR-0017) and by the Data Model;
- assignment, claim, revision checks, the distinct-actor rule and Partner scoping apply as in the UI;
- calls are idempotent, so a retry never acts twice;
- it can only perform an action the current Human Task allows; it never skips or jumps steps and never exposes Elsa bookmark ids (ADR-0013).

Every Step Endpoint call acts as a real person, the step owner, authenticated with a Personal API Token (ADR-0031). The audit records username, timestamp and action.

## Consequences

Step Endpoints are published with the Release like any Definition and appear in the Application's OpenAPI catalogue. Non-person callers use Service Identities (ADR-0032), which cannot call Step Endpoints.
