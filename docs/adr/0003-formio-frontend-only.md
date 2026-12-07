---
status: accepted
---

# Form.io frontend packages for building and rendering Forms, no Form.io server

Forms are built visually by developers with the open-source Form.io builder and rendered with the Form.io renderer, both embedded in the React frontend. Form schemas are stored in PostgreSQL and served by the .NET backend; the hosted Form.io service, Form.io's commercial server, its premium components (including File) and MongoDB are not used (ADR-0050). Validation is handled as in ADR-0017. A simpler custom form schema and renderer was considered and rejected by the owner in favour of drag-and-drop building.

## Consequences

Licence of the pinned packages, offline bundling of all assets, React 19 compatibility, Arabic RTL support and styling under our Themes (ADR-0021) are verified in Phase 0 test P4 (architecture spec §7).

## Research

- [form-engines](../research/form-engines.md)
