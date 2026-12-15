---
status: accepted
---

# Master-detail data is a Detail List inside the header's Business Record

The owner decided on 2026-12-15 that the MVP builds master-detail Applications: one header (an invoice, a purchase request, a disclosure) with many lines that the user adds, edits and removes on the same Form. This changes ADR-0009's 2026-12-11 amendment, which made one-to-many child lists post-MVP, and ADR-0017's supported Form.io subset.

## Decision

- A Data Model field may have type **`list`**: a **Detail List**. It declares its own typed sub-fields (`"fields": [...]`, the same field types and constraints as a top-level field, except `list` and `attachment`), plus `minRows` and `maxRows`. `maxRows` is required and at most 500.
- The rows are stored **inside the header's Business Record** (`data.<list>` is a JSON array of objects). Each **Detail Row** carries a server-generated `_rowId` (UUID) so history, Rules and Managed Tables can name a row across edits. The header and its rows have one revision and are written in one transaction; there is no partial save of lines.
- `Records` validates every row against the sub-fields of the Data Model Version pinned by the asking Release (ADR-0009 amendment), plus `minRows`/`maxRows`. Errors name the row: `lines[3].amount`.
- **Permissions** (ADR-0047) are granted on the list field (`read`/`write` on `Invoice.lines`) and may be narrowed per sub-field (`Invoice.lines.amount`). A user without `read` on a sub-field never receives it; a write that changes an unwritable sub-field is refused, as for top-level fields.
- **Forms:** Form.io's **`datagrid`** joins the supported palette (ADR-0017) as the **Data Grid** component. It binds to a `list` field, its child components bind to the sub-fields, and Publish applies the "stricter, never looser" check per sub-field. `editgrid`, `multiple` and nested grids stay unsupported.
- **Rules** (ADR-0007) gain row aggregates (`sum`, `count`, `min`, `max`, `any`, `all`) over a Detail List, in both evaluators with the same conformance corpus. A Form cannot calculate with Form.io JavaScript; a total is a Calculation Rule.
- **Additive changes** (ADR-0018): adding a list, adding an optional sub-field or raising `maxRows` is allowed; removing or narrowing a sub-field is refused like a top-level field.
- **Managed Tables** (ADR-0005, #98): a Detail List becomes a child table in the Application's schema with `application_id`, the parent id, `_rowId` and the same RLS policy. `Records` keeps the same interface for both Storage Modes.
- **Independent child records** (a line with its own lifecycle and Workflow) are not Detail Rows. They stay separate Entities linked by a Reference field (#183).

## Considered Options

- **Child Entities with a reference to the header, edited on the header Form:** a multi-record transaction on every save, per-row revisions and permissions, and no single Business Record for a Human Task step. Rejected for the line items case; kept for independent records (#183).
- **Form.io `editgrid`:** a modal per row and template markup that ADR-0017 forbids. Rejected.
- **Leave master-detail post-MVP (ADR-0009 amendment):** rejected by the owner, who wants complex Applications in the MVP.

## Consequences

- Records, the Data Model designer, the Form palette, Publish validation, the record page, history, Endpoints and OpenAPI, Rules, Managed Tables and the Storage Mode switch each gain Detail List support (tracker #376: #377 to #382).
- A Business Record grows with its rows; `maxRows` (at most 500) bounds it.
- Grids and Reporting Views show the header; listing Detail Rows across records is a later Reporting View change.
