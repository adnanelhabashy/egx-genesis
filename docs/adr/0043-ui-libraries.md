---
status: accepted
---

# UI libraries: TanStack Table, Puck behind our own Page schema, ECharts, shadcn/ui

- **Grids:** TanStack Table (MIT, headless). Grouping, aggregates, paging and Excel/CSV export run on the server through `Records`, so isolation and Partner scoping always apply; we build the grid UI ourselves.
- **Page and Dashboard builder:** Puck (MIT). Pages are stored in our own Page schema and converted to and from Puck's format at the edge, because Puck is pre-1.0 and recently renamed; if it changes or dies, saved pages survive and only the editor is replaced.
- **Charts:** Apache ECharts (Apache-2.0), with Arabic locale and ARIA descriptions.
- **Design system:** shadcn/ui, which supports RTL.

## Considered Options

- AG Grid Enterprise and MUI X Pro/Premium: their licences forbid use in application builders and low-code products, so they cannot simply be bought; their free editions lack grouping, aggregation and export.
- GrapesJS: edits raw HTML/CSS (forbidden by ADR-0021) and its embeddable SDK is commercial. Craft.js: no commits since February 2025.
- Highcharts: requires a paid licence even for internal use.

## Consequences

Puck editor RTL behaviour, ECharts RTL and the licence of a .NET Excel writer for server-side export are verified in Phase 0.

## Research

- [ui-licensing](../research/ui-licensing.md)
