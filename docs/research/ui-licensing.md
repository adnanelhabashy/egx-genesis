# UI component licensing: grids, page builder, charts, design system

Resolves #5. Researched 2026-12-06 against vendor docs, licence texts, source repositories and the npm registry. Versions are the npm `latest` tag on that date. Spec §18.2 still applies: re-check every licence against the exact pinned version in Phase 0.

Context that changes the question since #5 was written:

- React Flow is out of scope: Elsa Studio is the workflow designer (ADR-0026). It is listed at the end for completeness only.
- Grids **and** the Page and Dashboard builder are MVP (ADR-0036).
- The frontend is a Vite React SPA with a small Runtime bundle and a separate Studio bundle (ADR-0025).
- Themes use tokens and Layout Templates; no custom CSS (ADR-0021). Permissive, self-hostable licences are preferred (ADR-0010).

## TL;DR

1. **Commercial trap: AG Grid Enterprise and MUI X Pro/Premium licences forbid use in an application builder or UI designer.** EGX Genesis is one. Neither can be bought off the shelf for this platform; it would need a separately negotiated written agreement. The spec's §9 assumption ("budget for licensing") does not hold.
2. **Grids: use TanStack Table (MIT, headless) with shadcn/ui table markup.** It leaves grouping, aggregation, paging, sorting and filtering to the server, which ADR-0036 and the "backend is authoritative" invariant require anyway. Excel export becomes a server-side worker job, which spec §9 already asks for.
3. **Page and Dashboard builder: use Puck (MIT).** It has JSON output, a restricted component config, `allow`/`disallow` lists per slot, a permissions API and viewport previews. It is still pre-1.0 and was recently renamed, so pin it and keep it behind our own `PageVersion` schema.
4. **Charts: Apache ECharts (Apache-2.0).** It ships an Arabic locale and ARIA descriptions. Avoid Highcharts, which needs a paid licence even for internal use.
5. **Design system: shadcn/ui has supported RTL directly since January 2026.** Radix offers `DirectionProvider`. Since July 2026 shadcn/ui defaults to Base UI; Radix is still supported.

## Matrix

| Area | Candidate | Licence (npm `latest`) | Paid / restricted parts | React 19 | RTL | Offline | Verdict |
|---|---|---|---|---|---|---|---|
| Grid | AG Grid Community `ag-grid-community` 36.3.0 | MIT | None, but grouping, aggregation, server-side row model, Excel export, set filter, clipboard and range selection are all in Enterprise | Yes (`ag-grid-react` peer `^19.0.0`) | `enableRtl` | Yes | Allowed, but lacks §9 grouping on server data |
| Grid | AG Grid Enterprise `ag-grid-enterprise` 36.3.0 | Commercial EULA | Whole package; **EULA §3.7(b) bars application builders and UI designers** | Yes | Yes | Licence key; offline check not stated | **Blocked** without a negotiated agreement |
| Grid | TanStack Table `@tanstack/react-table` 9.3.1 | MIT | None | Peer `react >=18` | Headless: inherits our markup | Yes | **Recommended** |
| Grid | MUI X Data Grid `@mui/x-data-grid` 9.19.0 | MIT | MIT version limited to 100 rows per page; grouping and Excel export are Premium | Yes | Material styling, not our tokens | Yes | Poor fit (second design system) |
| Grid | MUI X Pro/Premium `@mui/x-data-grid-pro`… | Commercial EULA | **EULA §2.2 bars no-code/low-code products and application builders** | Yes | — | Key checked offline | **Blocked** without a negotiated agreement |
| Builder | Puck `@puckeditor/core` 0.24.2 (was `@measured/puck`, last 0.20.2) | MIT | Puck Cloud and Puck AI are optional hosted services; not needed | Peer `^18 \|\| ^19` | RTL fixes merged (PR #861) | Yes | **Recommended** |
| Builder | GrapesJS `grapesjs` 0.23.9 | BSD-3-Clause | Studio SDK / embedded editor is an Enterprise, contact-sales product | `@grapesjs/react` 2.0.0, peer `^18 \|\| ^19` | Not documented | Core yes | Rejected: an HTML/CSS editor works against ADR-0021 |
| Builder | Craft.js `@craftjs/core` 0.2.12 | MIT | None | Peer includes `^19` | Not documented | Yes | Rejected: no commits since 2025-02-14 |
| Builder | Custom schema-driven builder | Ours | — | — | Ours | Yes | Fallback if Puck fails a spike |
| Charts | Apache ECharts `echarts` 6.1.0 | Apache-2.0 | None | Wrapper `echarts-for-react` 3.1.0 (MIT) | Arabic locale `langAR`; RTL layout unverified | Yes (npm) | **Recommended** |
| Charts | Recharts `recharts` 3.11.3 | MIT | None | Yes | Unverified | Yes | Alternative (SVG; shadcn/ui charts are built on it, unverified) |
| Charts | Chart.js 4.6.3 + `react-chartjs-2` 6.0.0 | MIT | None | Yes | Unverified | Yes | Alternative |
| Charts | visx 4.0.0, nivo 0.99.0 | MIT | None | Yes | Unverified | Yes | Lower-level or less active alternatives |
| Charts | AG Charts `ag-charts-community` 14.3.0 | MIT (Enterprise commercial) | Enterprise sold as part of the AG Grid Enterprise Bundle | — | — | — | Avoid Enterprise (same EULA family as AG Grid, unverified) |
| Charts | Highcharts | Commercial | **Paid licence needed for any company use**, internal included | — | — | — | **Rejected** |
| Design | shadcn/ui + Radix (`radix-ui` 1.8.2) | MIT | None | Peer includes `^19` | Built-in RTL since Jan 2026; `DirectionProvider` | Yes (code is copied into the repo) | **Recommended** |
| Canvas | React Flow `@xyflow/react` 13.0.3 | MIT | Pro subscription covers only examples and support | Peer `>=18` | — | Yes | Not needed (ADR-0026) |

## Grids

### Spec §9 needs these features. Which grid has them?

| §9 feature | AG Grid Community | AG Grid Enterprise | MUI X MIT | MUI X Pro/Premium | TanStack Table |
|---|---|---|---|---|---|
| Server-side paging | Infinite row model (flat lists only) | Server-side row model | Yes, max 100 rows per page | Yes | State only; the server pages |
| Grouping with group counts and aggregates | **No** | Yes | **No** | Premium | Grouping state only; the server groups and aggregates |
| Typed filters | Basic filters (set filter is Enterprise) | Yes | Single filter | Multi-filter (Pro) | State only |
| CSV export | API only | Yes | Not checked | Yes | Server-side (planned) |
| Excel export | **No** | Yes | **No** | Premium | Server-side (planned) |
| Column resize, reorder, visibility | Yes | Yes | Partly (reorder and pinning are Pro) | Yes | Yes |
| RTL | Yes | Yes | Material | Material | Our markup |

Sources:

- AG Grid Community is MIT and Enterprise needs a commercial EULA. Row grouping, pivoting and aggregation, the server-side row model, Excel export, master/detail, clipboard, range selection and tool panels are all Enterprise. ([community vs enterprise](https://www.ag-grid.com/react-data-grid/community-vs-enterprise/))
- Community gets the client-side and infinite row models; server-side and viewport are Enterprise. The infinite model is for "a large, flat (not grouped) list". ([row models](https://www.ag-grid.com/react-data-grid/row-models/))
- "Community version supports api CSV Export but not Context Menu." ([csv-export](https://www.ag-grid.com/react-data-grid/csv-export/))
- The set filter is marked `enterprise: true`. ([filter-set](https://www.ag-grid.com/react-data-grid/filter-set/))
- RTL uses `enableRtl`. ([rtl](https://www.ag-grid.com/react-data-grid/rtl/))
- MUI X: "The Data Grid (MIT license) is limited to pages of up to 100 rows" ([pagination.md](https://raw.githubusercontent.com/mui/mui-x/master/docs/data/data-grid/pagination/pagination.md)). Premium adds row grouping, aggregation and Excel export; Pro adds advanced filtering and column pinning ([overview.md](https://raw.githubusercontent.com/mui/mui-x/master/docs/data/data-grid/overview/overview.md), [licensing.md](https://raw.githubusercontent.com/mui/mui-x/master/docs/data/introduction/licensing/licensing.md)).
- TanStack Table: "lets you bring your own backend or other manual approach to processing data for features such as filtering, grouping, sorting, expanding, aggregating, faceting, and pagination." It also states that "when the server owns pagination, it should also own any filtering, grouping, sorting, or aggregation". ([client-side-vs-server-side.md](https://raw.githubusercontent.com/TanStack/table/main/docs/guide/client-side-vs-server-side.md), MIT per [repo](https://github.com/TanStack/table))

### Commercial-licence traps

**Trap 1: AG Grid Enterprise EULA §3.7(b)** ([EULA, latest](https://ag-grid.com/eula/AG-Grid-Enterprise-License-Latest.html)) requires that the software is

> "not redistributed as part of any Application that can be described as a development toolkit or library, a wrapper, an application builder, a website builder, a user interface designer, or any application that is intended for use by software, application, or website developers or designers, or has a similar purpose or functionality (as determined by the Licensor), and the Licensee will ensure that each Application is designed to prevent internal users or Customers from using the Software Materials and any Modifications in this way"

This applies to internal distribution too: the clause opens with "whether to Customers … or internally". EGX Genesis lets Creators define Grids, so it is "an application builder" and "a user interface designer". Using Enterprise even in the Runtime bundle is risky, because Grid Definitions written in Studio configure it.

**Trap 2: AG Grid developer counting, EULA §3.4.** "each developer developing with or modifying JavaScript code as part of the creation or Modification of an Application's user interface … shall constitute a separate Licensee Developer". All frontend developers count, whether or not they touch the grid.

**Trap 3: AG Grid pricing.** The pricing page lists Enterprise as a perpetual licence with 1 year of updates, per developer. It routes external, customer-facing apps of any team size to sales ([license-pricing](https://www.ag-grid.com/license-pricing/)). That matters for External Applications (ADR-0027). The page does not show prices. The "from $999 / $1,498 per developer" figures come from search snippets of AG Grid's own landing pages and are **unverified**.

**Trap 4: watermark.** Without a key, Enterprise shows a watermark and console warnings in production ([license-install](https://www.ag-grid.com/react-data-grid/license-install/)). Whether the key is validated offline is **not stated**.

**Trap 5: MUI X EULA §2.2** (2024 text, read from the [ScanCode LicenseDB copy](https://scancode-licensedb.aboutcode.org/mui-x-eula-2024.html) because mui.com could not be reached from this environment; the live text is at [mui.com/legal/mui-x-eula](https://mui.com/legal/mui-x-eula)):

> "Licensee may not use the Software, or any portions thereof, for any project, including a no-code/low-code product, that can be described as a development toolkit or library, an application builder, a website builder, a user interface designer, or any project that is intended for use by developers or designers or has a similar purpose or functionality, except with the express written agreement of Licensor."

Other MUI X terms: licences are per concurrent frontend developer and annual. Production use continues forever for versions released during the term, but development use stops when the term ends. The key is checked "without making any network requests". Without a key, the grid shows a watermark in development and production ([licensing.md](https://raw.githubusercontent.com/mui/mui-x/master/docs/data/introduction/licensing/licensing.md)). MUI announced application-based licensing and new prices in 2026 ([blog](https://mui.com/blog/2026-mui-x-price-changes/)). **Not read**, and whether §2.2 changed is unverified.

**Note on the MIT editions.** AG Grid Community and the MUI X MIT grid are plain MIT, which has no field-of-use limit, so they are safe to use in a builder. The problem is only the commercial tiers.

### Recommendation

Use **TanStack Table** in a platform Grid Component styled with shadcn/ui table primitives and Theme tokens.

- Grouping, aggregates, sorting, filtering and paging go to `POST /grids/{key}/query` through `Records`. The browser never computes totals over partial data (spec §9.2).
- Excel and CSV export run as background worker jobs on the server (spec §9 "background processing for large jobs"). A server-side xlsx library is a separate .NET licensing check: **open question**.
- Virtualisation needs a separate package, `@tanstack/react-virtual`. Its licence and React 19 support are **unverified**.
- Cost: we build the grid UI ourselves (group rows, column menus, resize, keyboard navigation, ARIA grid pattern). That build effort is the price of avoiding the licence trap. Budget for it in the ADR-0036 MVP scope check.

## Page and Dashboard builder

| | Puck | GrapesJS | Craft.js |
|---|---|---|---|
| Licence | MIT. "permits internal and commercial use" ([README](https://github.com/puckeditor/puck)) | BSD-3-Clause core; Studio SDK / "Embedded editor SDK" is Enterprise, contact sales ([pricing](https://grapesjs.com/pricing)) | MIT ([repo](https://github.com/prevwong/craft.js)) |
| Maturity | 13.8k stars; v0.24.2 on 2026-11-23; actively released | 26.5k stars; active | 8.8k stars; **last commit 2025-02-14**; 0.2.x |
| React 19 | Peer `^18.0.0 \|\| ^19.0.0` | `@grapesjs/react` peer `^18 \|\| ^19` | Peer includes `^19` |
| Output | JSON `{content, root, zones}`; `zones` is being replaced by slot fields ([data](https://puckeditor.com/docs/api-reference/data-model/data)) | HTML/CSS templates plus project data | JSON via `query.serialize()` |
| Restricted catalogue | `config.components` is the whole palette ([config](https://puckeditor.com/docs/api-reference/configuration/config)); slots take `allow`/`disallow` ([slot](https://puckeditor.com/docs/api-reference/fields/slot)); permissions API for drag, duplicate, delete, edit and insert, resolvable per instance ([permissions](https://puckeditor.com/docs/api-reference/permissions)) | Designed for free-form HTML/CSS editing | A framework: we build the whole editor UI |
| Breakpoint previews | Same-origin iframe viewports ([docs](https://puckeditor.com/docs)) | Yes | Build it ourselves |
| RTL | RTL fix merged 2025-01-30 ([PR #861](https://github.com/puckeditor/puck/pull/861)); editor i18n issue [#1316](https://github.com/puckeditor/puck/issues/1316) closed | Not documented | Not documented |

**Recommendation: Puck.**

- Its config object maps directly to "registered Components" (spec §5, ADR-0036), and its JSON output fits `PageVersion` (spec §15).
- Risks:
  - It is still 0.x.
  - The npm package was renamed from `@measured/puck` to `@puckeditor/core`.
  - `zones` is being deprecated in favour of slots.
  - Mitigation: store our own versioned Page schema and convert to and from Puck data at the edge, so an editor upgrade never migrates published Releases (ADR-0006).
- Puck Cloud and Puck AI are optional hosted services, so they do not affect ADR-0010. Keep them out of the bundle.
- Arabic labels for the editor UI and RTL behaviour of the editor (not just the canvas) need a Phase 0 spike: **unverified**.
- GrapesJS is rejected because it edits HTML and CSS, which ADR-0021 forbids, and its embeddable SDK is commercial.
- Craft.js is rejected as stale.

## Charts

- **Apache ECharts** 6.1.0 is Apache-2.0 under the Apache Software Foundation ([repo](https://github.com/apache/echarts)). It ships `src/i18n/langAR.ts` (Arabic) and `langFA.ts` ([i18n folder](https://github.com/apache/echarts/tree/master/src/i18n)). It supports accessibility through `aria` auto-descriptions and decal patterns for colour-blind users ([handbook](https://echarts.apache.org/handbook/en/best-practices/aria/)); the handbook switches between `aria.show` and `aria.enabled`, so check the option reference. Whether it mirrors legends and axes automatically for RTL is **unverified**: spike it. It renders to canvas, so pair it with a data-table fallback for WCAG.
- **Recharts, Chart.js, visx and nivo** are all MIT, and all except Chart.js (no React peer) list React 19 in their peer dependencies (npm registry). They are fallbacks.
- **Trap: Highcharts.** "The Internal License authorizes the Licensee to use the Licensed Software for internal purposes only". Every company use needs a paid Internal, SaaS or OEM licence ([shop](https://shop.highcharts.com/)).
- **Trap: AG Charts Enterprise** is sold with the AG Grid Enterprise Bundle ([community vs enterprise](https://www.ag-grid.com/react-data-grid/community-vs-enterprise/)). It probably carries the same §3.7(b) restriction: **unverified**.

## Design system: shadcn/ui and Radix RTL

- shadcn/ui: "first-class support for right-to-left (RTL) layouts" ([rtl docs](https://ui.shadcn.com/docs/rtl)), added January 2026 ([changelog](https://ui.shadcn.com/docs/changelog)).
  - Setting `rtl: true` in `components.json` makes the CLI rewrite physical classes to logical ones (`left-*`→`start-*`, `slide-in-from-right`→`slide-in-from-end`) and adds `rtl:rotate-180` to directional icons.
  - This works only for newer styles (`radix-nova`, `base-nova`). Calendar, Pagination and Sidebar need manual migration.
  - Known `tw-animate-css` issue: logical slide utilities fail, so pass `dir` to portal content such as Popover and Tooltip.
- Radix `Direction.Provider` sets a global `dir` that "all of the primitives" follow ([direction-provider](https://www.radix-ui.com/primitives/docs/utilities/direction-provider)). `radix-ui` 1.8.2 is MIT with React 19 peer support.
- Since July 2026, "Base UI as the Default" ([changelog](https://ui.shadcn.com/docs/changelog)). Radix is still supported. Pick one primitive layer in Phase 0 and stick with it. Base UI's licence and RTL support were **not checked**.
- shadcn/ui copies component code into our repo, which suits ADR-0021: one token layer and no runtime dependency on a CDN.

## Workflow canvas (obsolete per ADR-0026)

`@xyflow/react` 13.0.3 is MIT. "React Flow is open-source MIT-licensed software, and it will be forever." Pro ($169 and $289 a month, or Enterprise) buys only examples, priority issues and support ([pro](https://reactflow.dev/pro)). No trap, and no longer needed.

## Unverified or open

- AG Grid prices, and whether its licence key validates offline.
- The current MUI X EULA text after the 2026 pricing change.
- RTL behaviour of the Puck editor UI and of ECharts, and Puck editor localisation into Arabic.
- Base UI licence and RTL support, and `@tanstack/react-virtual`.
- A .NET Excel writer for server-side export: separate licence check (some popular ones are commercial).
- Transitive dependency licences of every pinned package (spec §18.2).
