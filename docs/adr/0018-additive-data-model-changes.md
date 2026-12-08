---
status: accepted
---

# Data Model changes are additive only, so Rollback is always safe

A published Data Model Version may only add to or relax the previous one: add a field, make a field optional, widen a type. A rename or removal is done by adding the new field, copying the data and marking the old field **Retired**: hidden from Creators, data kept, still readable by older Releases and pinned Workflow Instances. The rule applies to both Storage Modes.

Physically dropping a Retired field's column or data is a separate, explicit Admin cleanup, allowed only when no active Release or running Workflow Instance references it.

Because every older Release sees a schema that still contains everything it needs, Rollback to any earlier Release never breaks on Data Models.

## Allowed changes (enforced at Publish)

The migration planner accepts only this allowlist:

- add an optional field;
- add a required field only with a Creator-provided default value;
- make a field optional;
- widen a type only where PostgreSQL does it without rewriting the table (the planner keeps the list, e.g. longer maximum text length);
- add an index, built concurrently.

Any other change (e.g. `int` to `bigint`) is done as add new field, copy in batches, retire the old field. Every migration step runs with a lock timeout and fails fast rather than blocking users; constraints are added unchecked and validated afterwards. A Creator gets a clear error at Publish instead of a production surprise.

## Considered Options

- Separate Data Model lifecycle with Rollback not touching models: older Releases can break against newer models.
- Block Rollback for Releases that changed a Data Model: Rollback fails exactly when it is needed.
- Allow all widening and run large migrations in maintenance windows: needs planned downtime.

## Phase 0 P7 result

**PASS** ([issue #48](https://github.com/adnanelhabashy/egx-genesis/issues/48)). Every allowlisted change ran under `lock_timeout` without blocking users; constraints were added `NOT VALID` then validated, and indexes built `CONCURRENTLY`. The allowlist did not need narrowing. [Results](../research/migration-planner.md)

## Research

- [schema-migrations](../research/schema-migrations.md)
