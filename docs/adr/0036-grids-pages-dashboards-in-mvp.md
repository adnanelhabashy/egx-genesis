---
status: accepted
---

# Configurable Grids and the Page and Dashboard builder are both MVP

Grids are Definitions: columns, filters, sorting, server-side paging and export limits, always queried through `Records` (ADR-0001) so isolation and Partner scoping apply automatically. Creators also get a Page and Dashboard builder in the MVP: free layouts assembled from registered Components (Grids, Forms, KPI cards, charts, text, actions, Task Inbox) with bindings, breakpoint previews and accessibility checks. All Components render through the platform's design system, so Themes (ADR-0021), Arabic RTL and WCAG 2.2 AA apply.

The owner chose a production-grade experience from the first delivery over a fixed-layout MVP with Grids only.

## Considered Options

- Grids with a fixed layout and simple KPI cards in the MVP, builder later: smaller first delivery, rejected.
- Hand-coded React screens per Application: breaks the no-deployment promise.

## Consequences

The builder choice (Puck, another builder, or a custom schema-driven builder), the grid library and the chart library depend on the UI licensing research. The first delivery grows substantially; the MVP scope cut must re-check the total.
