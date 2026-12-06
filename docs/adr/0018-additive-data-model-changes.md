---
status: accepted
---

# Data Model changes are additive only, so Rollback is always safe

A published Data Model Version may only add to or relax the previous one: add a field, make a field optional, widen a type. A rename or removal is done by adding the new field, copying the data and marking the old field **Retired**: hidden from Creators, data kept, still readable by older Releases and pinned Workflow Instances. The rule applies to both Storage Modes.

Physically dropping a Retired field's column or data is a separate, explicit Admin cleanup, allowed only when no active Release or running Workflow Instance references it.

Because every older Release sees a schema that still contains everything it needs, Rollback to any earlier Release never breaks on Data Models.

## Considered Options

- Separate Data Model lifecycle with Rollback not touching models: older Releases can break against newer models.
- Block Rollback for Releases that changed a Data Model: Rollback fails exactly when it is needed.
