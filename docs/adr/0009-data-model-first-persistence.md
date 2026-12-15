---
status: accepted
---

# Data Models with two storage modes per Entity, both from the start

Creators design logical Data Models (Entities, fields, types, relationships) independently of Forms, Workflows and Endpoints, which bind to Entities through explicit mappings; five approval Forms on one request share one Business Record. Each Entity is stored in one of two **Storage Modes**, both available in the MVP:

- **Record Store**: Business Records in a shared PostgreSQL store with a JSONB payload, the Entity type and the Data Model Version, validated on the server against that Version. Changing the model creates a new Version; no DDL runs.
- **Managed Table**: a generated, typed PostgreSQL table with real constraints. Changes go through a reviewable schema diff and migration run by a restricted migration identity; only additive changes are allowed (ADR-0018).

Record Store gives flexibility and safe evolution with pinned Workflow Instances; Managed Table gives integrity and reporting performance where an Entity needs it. The owner chose to offer both from the start rather than defer Managed Tables.

## Choosing and switching Storage Mode

The Creator picks the Storage Mode when creating an Entity. Switching an existing Entity's mode is allowed in the MVP, **one way only (Record Store → Managed Table)**, as a planned data migration; the reverse would drop database constraints and has no known need: the Reviewer approves it and the Admin runs it. Workflow Instances pinned to older Versions must keep working across the switch.

## Consequences

The schema migration pipeline (diff, approval, migration identity, expand-and-contract, compatibility with pinned Releases) is MVP work. Neither Form.io nor Elsa provides any of this; the data service must apply the same validation and permissions in both modes.

## Phase 0 P7 result

**PASS** ([issue #48](https://github.com/adnanelhabashy/egx-genesis/issues/48)). The one-way Record Store → Managed Table switch ran online on a 1-million-row table with pinned readers intact. Gaps (dual-write window, quarantine, identifier validation) are in #99. No change to this decision. [Results](../research/migration-planner.md)

## Research

- [schema-migrations](../research/schema-migrations.md)

## Amendment (2026-12-11)

A write is validated against the Data Model Version pinned by the asking Release, not against the Version stored on the record. Only the submitted fields are validated, plus the required rules of that Version. The result is merged into the stored values: fields written by a newer Version are kept, and the stored `data_model_version` never goes down. An instance pinned to v1 can therefore update a record last written under v2 without dropping v2 fields.

Relationships are reference fields (many-to-one) only. A Reference points at one Business Record; there is no delete, and a reference to a hidden or missing record is shown as `not available`, never as a raw id. Child lists (one-to-many) are post-MVP. *Superseded on 2026-12-15 by [ADR-0057](0057-detail-lists-master-detail.md): line items are a Detail List inside the header's Business Record; independent child records stay Reference fields.* The `Records` interface validates that both ends belong to the same Application and that the caller may read the target.
