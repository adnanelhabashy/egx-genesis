---
status: accepted
---

# Step settings narrow role field permissions and never widen them

A Creator often needs the same Application Role to have different field rights at different Human Task steps: a reviewer edits `amount` at step 1, only reads it at step 2, and must not see `salary` at step 3. Role permissions alone (ADR-0047) cannot express that without creating duplicate roles.

## Decision

- **Step Field Access** is a per-field setting (`read`, `write` or `hidden`) on the Human Task activity. A field not listed keeps the Application Role's rights.
- Step settings **only narrow** the Application Role's field permissions and never widen them: `write` on a field the role cannot write stays not writable.
- `StepFieldAccess.Effective` in the Workflows module is the single rule: Hidden means no read and no write; Read means read only if the role reads; Write means write only if the role writes; a missing entry means the role's rights.
- The setting is snapshotted into `workflows.human_tasks.field_access` when the task is created, so a running instance keeps the rights its task was created with (ADR-0006). `workflows.human_tasks` stays Application-scoped under its existing row-level security, with a CHECK constraint on the allowed values.
- Enforcement is server-side. Hidden fields are removed from the task payload, the Form schema sent to the browser and the step's Submission Receipt. A submitted key that is not Write at the step is refused on Complete, Save progress and the Step Endpoint with the field named; `Records` remains the authority and re-checks role grants on every write (ADR-0001, ADR-0047).
- Publish validation refuses a field key that is not on the step's Form, an unknown access value, and `hidden` on a required field the Form does not prefill, so a step can never be impossible to complete.
- In Elsa Studio, Creators set the access with a dropdown per Form field (*Role default · Read · Write · Hidden*). UI visibility is display only, never authorization.

## Considered Options

- **Letting a step widen a role's grants:** rejected, because it would bypass `Records` as the single authorization authority.
- **Hiding fields only in the browser:** rejected, because a caller could still read the value through the task payload, Form schema, Receipt or API.
- **Per-role field access at each step:** out of scope; the step setting applies to whoever acts on the step (assignee, queue claimer, escalation role or delegate). Conditional hiding stays in Form Rules (ADR-0007).

## Consequences

- Creators get per-step least privilege without duplicating Application Roles.
- Every task row carries a small immutable JSON snapshot; history and audit keep their existing shape.
- Grids and Reports continue to use role permissions only.
