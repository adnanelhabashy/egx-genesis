# Phase 0 research: UI libraries in Arabic RTL, offline, and server-side Excel export (gate P9)

Issue #50, ADR-0043 (UI libraries), ADR-0050 (free/open-source only),
ADR-0051 (Telerik Reporting exception). Proof harness:
`web/tests/ui-rtl-offline.mjs` (real Chromium, `vite preview`, every
non-localhost request aborted) driven by
`src/EgxGenesis.Api.Tests/Spikes/UiRtl/` and the ClosedXML slice
`src/EgxGenesis.Api.Tests/Spikes/Excel/`.

## Result

- **TanStack Table 9.3.1 — PASS.** Headless, so RTL is our own markup: the
  grid inherits `dir="rtl"`, the first (company) column renders rightmost,
  and Arabic headers/data render correctly. The sort interaction works:
  clicking the Arabic value header flips the first row to the highest, then
  the lowest, value.
- **ECharts 6.1.0 — PASS.** Ships an Arabic locale
  (`echarts/i18n/langAR-obj.js`, registered with `registerLocale('AR')`).
  RTL layout is explicit: `yAxis.position: 'right'` plus `xAxis.inverse`
  gives Arabic reading order. Canvas rendering and Arabic tooltips work
  with zero external requests.
- **Puck (`@puckeditor/core` 0.24.2, the audited rename of
  `@measured/puck`) — PASS.** No RTL mode exists; the spike renders it
  inside a `dir="rtl"` container. The drawer, canvas and edit panel remain
  usable: a component drags in, Arabic content renders, and the edit panel
  shows the Arabic field label. Caveats below.
- **ClosedXML 0.105.1 — PASS (server side).** Arabic sheet names, headers
  and values round-trip exactly; numbers stay numeric cells; sheets are
  written with `RightToLeft = true` so Excel opens them right-to-left.
- **Telerik report viewer — BLOCKED, not failed.** See below.

## Findings and surprises

1. **Puck's default stylesheet imports the Inter font from the internet**
   (`https://cdn.puck.run/editor/inter.css`). Puck ships `no-external.css` for
   exactly this; importing that variant keeps the editor fully offline.
2. **Puck renders the page canvas inside a `srcdoc` iframe**
   (`#preview-frame`). Drop targets and dragged components live in the
   iframe document; the drawer and edit panels live in the host document.
   Any harness (or RTL test tooling) must cross that frame boundary.
3. **Puck renders field labels twice** (one hidden copy, one live); text
   assertions must target the visible one. Field labels come from the field
   key, so Arabic field keys give Arabic labels.
4. **dnd needs real pointer sequences in viewport coordinates.** The Puck
   editor sat below the fold; synthetic events at page coordinates landed
   on `<html>`. Scroll into view first, then press-move-release in steps.
5. **TanStack Table v9 is a major API rewrite** (`useTable` +
   `tableFeatures({...})`; `useReactTable` survives only under
   `@tanstack/react-table/legacy`). Fine for us — grids are headless and
   our own markup — but v8 examples do not apply.
6. **ECharts has no document-level RTL switch**; RTL is per-option (axis
   positions, `inverse`). The shipped Arabic locale covers UI strings
   (toolbox, legend), not layout.
7. **ClosedXML 0.105 exposes sheet RTL as `worksheet.RightToLeft`** (not
   `SheetView.RightToLeft`, which older blog posts show).

## Telerik report viewer — blocked, with the exact prerequisite

The viewer half is reachable: `@progress/telerik-react-report-viewer`
32.26.1125 installs from public npm under the Telerik EULA (allowed by the
ADR-0051 exception). But the viewer is a shell: every page, parameter and
document it displays is produced by the **Telerik Reporting REST service**,
which ships only in the commercial `Telerik.Reporting` NuGet packages. Per
ADR-0051 those come from the internal mirror of the Telerik feed, with the
licence key on developer machines — neither the feed credentials nor any
cached package exists on this machine (only `nuget.org` is configured).
Rendering "a sample report" without the engine would mean writing a fake
REST service that echoes our own HTML — a mock, not a proof, so it was not
done.

**To finish gate P9's viewer half:** run on a machine with the internal
Telerik mirror configured (or the packages cached), stand up the Reporting
REST service with a sample report on a Reporting-View-shaped data set, embed
the viewer in the spike page, and extend `ui-rtl-offline.mjs` with the same
offline + RTL assertions. Until then the architecture-spec gate table
records P9 as partial.

## Follow-ups

- No library failed, so the "swap the failing library" criterion was not
  triggered.
- The open licence question in ADR-0051 (designer embedding, spec §11)
  must be answered before Phase 5 design work.
- Puck's RTL behaviour is "usable", not "native"; if the Studio needs a
  right-side drawer and mirrored layout, that is our own Page-schema
  editor shell wrapping Puck — worth an issue when Phase 4 starts.
