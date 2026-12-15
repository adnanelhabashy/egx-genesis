---
status: accepted
---

# Form.io validations are server-enforced step constraints; Data Model constraints apply everywhere

Developers build each Form visually in the Form.io builder, dragging components and setting validations from its UI. Two layers of constraints apply:

- **Data Model constraints** (type, required, range, length, format on the field) apply on every path that writes a Business Record: Form, Endpoint and Workflow.
- **Form constraints** set in the Form.io builder (required, min/max, length, pattern, email/date formats) apply only to that Form step. On Publish, EGX Genesis translates them into server-side validators, so the browser cannot bypass them.

A Form may only be stricter than its Data Model, never looser; Publish fails if a Form loosens a Data Model constraint. Form.io features outside the supported subset (custom JavaScript validation, calculated values, Form.io conditional logic, templates) are rejected at Publish; conditional behaviour stays in Rules (ADR-0007).

## Considered Options

- Forms as layout only, all constraints on the Data Model (this ADR's first version): rejected by the owner, who wants validations set visually in the builder.
- Form.io validation panel writes into the Data Model: makes a step-specific rule entity-wide.
- Full Form.io logic including custom JavaScript: breaks the security invariants.

## Consequences

EGX Genesis needs a translator from the supported Form.io validation subset to .NET validators, with tests proving browser and server agree on that subset.

## Research

- [form-engines](../research/form-engines.md)

## Amendment (2026-12-15)

The Form.io `datagrid` component joins the supported subset as the **Data Grid**, bound to a Detail List field; the "stricter, never looser" check applies per sub-field. `editgrid`, `multiple` and nested grids stay unsupported ([ADR-0057](0057-detail-lists-master-detail.md)).
