# Telerik Reporting web designer feasibility (issue #118, ADR-0051)

Date: 2026-12-17. Spike to de-risk the report designer and viewer work in #401 and pin the
Telerik package set for #118. Packages were restored into a scratch directory outside the
repository from `https://nuget.telerik.com/v3/index.json`; the temporary NuGet config with
credentials was deleted afterwards. No Telerik binaries, package caches, licence text or
credentials are recorded here or committed.

## Exact packages (verified 2026-12-17)

All Telerik packages are stable `20.3.26.1216` unless noted.

| Package | Version | Role |
|---|---|---|
| `Telerik.Reporting` | 20.3.26.1216 | Report definition API and rendering engine (PDF, HTML, etc. built in). Brings `Telerik.Licensing` `1.12.2`, `Newtonsoft.Json` 13.0.1 and Microsoft.Data.SqlClient 6.1.4. |
| `Telerik.Reporting.Services.AspNetCore` | 20.3.26.1216 | ASP.NET Core REST service controller (`ReportsControllerBase`, `[Route("api/[controller]")]`, so `api/reports`). Feeds viewers and exports. |
| `Telerik.WebReportDesigner.Services` | 20.3.26.1216 | Designer back-end controller (`ReportDesignerControllerBase`, `[Route("api/[controller]")]`, default client URL `api/reportdesigner/`). Pulls `Telerik.Reporting.JsonSerialization`, `Telerik.Reporting.WebServiceDataSource` and `Telerik.Reporting.GraphQLDataSource` (20.3.26.1216). Embeds the designer's CSS/JS, theme and jQuery UI 1.14.1 under `designerresources/`. |
| `Telerik.WebReportDesigner.Blazor` | 20.3.26.1216 | Designer client assets + Blazor wrapper (`WebReportDesigner` component). Static assets: `webReportDesigner.min.js`, `webReportDesigner.kendo.min.js`, `telerikReportViewer.min.js`, `webReportDesigner.min.css`, `webReportDesignerTheme.min.css`, `telerikReportViewer.min.css`, `fonticons.min.css`, `ReportingIcons.ttf`, `telerikReportViewerTemplate.html`. Depends only on `Microsoft.AspNetCore.Components.Web` 8.0.24. |
| `Telerik.ReportViewer.Blazor` | 20.3.26.1216 | Blazor viewer wrapper (`ReportViewer`) and `interop.js` only. It ships no viewer CSS/JS/template; those are in `Telerik.WebReportDesigner.Blazor` (or the npm viewer). |
| `Telerik.Reporting.OpenXmlRendering` | 20.3.26.1216 | XLSX/Word/PowerPoint rendering extensions. Depends on `DocumentFormat.OpenXml` 2.7.2, while the repository already pins 3.1.1 for ClosedXML; verify the unified version and XLSX rendering when #118 adds it. |
| `Telerik.Licensing` | 1.12.2 | Transitive licence validation package from nuget.org. The licence file was accepted at build time when passed as `TELERIK_LICENSE_PATH`; Telerik's build targets do not read `TELERIK_LICENSE_FILE` by that name. |

The Telerik engine also needs `Telerik.Reporting.OpenXmlRendering` only for Office formats;
PDF rendering is in `Telerik.Reporting`. Restore needs nuget.org as a second source because
several transitive dependencies (`Telerik.Licensing`, `Microsoft.Data.SqlClient`,
`DocumentFormat.OpenXml`, etc.) are not on the Telerik feed; mirror both sources.

For the Runtime viewer (issue #118 step 4), npm has `@progress/telerik-react-report-viewer`
`32.26.1216` (depends on `@progress/telerik-jquery-report-viewer` `32.26.1216`; peer
`jquery ^3.7.0`). It was not installed or tested in this NuGet-only spike; check its offline
asset story in #118.

## Client hosting and offline behaviour

- The Blazor README's sample loads jQuery from `ajax.googleapis.com`; that must not be used.
  Neither Telerik package bundles jQuery core. Serve jQuery 3.7.x locally. jQuery UI 1.14.1
  is embedded in `Telerik.WebReportDesigner.Services` and served from the same origin at
  `{serviceUrl}/designerresources/ext_js/jquery.ui-1.14.1.min.js` (plus its CSS); the
  designer loads it if `window.jQuery.ui` is missing.
- With `UseExternalTheme=true` the client stops loading `webReportDesignerTheme-*.min.css`
  and `webReportDesigner-*.min.css` from the designer service; reference the packaged CSS
  from `Telerik.WebReportDesigner.Blazor` instead. Scripts must load in order: jQuery,
  `webReportDesigner.kendo.min.js`, `telerikReportViewer.min.js`,
  `webReportDesigner.min.js`, then the interop script.
- No external stylesheet or font URLs were found; fonts and icons are local/data URIs. The
  designer JS contains a hardcoded Google Analytics collect endpoint, used only when the
  `SendAnonymousUsageData` preference is accepted. Set the Blazor component's
  `SkipCollectingUsageDataPrompt=true` (the preference defaults to false until accepted) so
  no analytics request or prompt appears, and keep the no-outbound-request assertion in the
  offline browser test.
- The viewer template shipped with the designer package references
  `_content/Telerik.WebReportDesigner.Blazor/styles/telerikReportViewer.min.css`; the
  `Telerik.ReportViewer.Blazor` package alone cannot render a viewer without those assets
  and a `TemplateUrl`.

## Theming with CSS variables

**Mostly yes, with rough edges.** The designer stylesheet uses 676 `var(...)` references and
the bundled theme defines about 520 custom properties on `:root`, largely Kendo UI tokens:

- colours: `--kendo-color-primary`, `--kendo-color-primary-hover`,
  `--kendo-color-primary-active`, `--kendo-color-on-primary`, `--kendo-color-app-surface`,
  `--kendo-color-on-app-surface`, `--kendo-color-surface`, `--kendo-color-surface-alt`,
  `--kendo-color-subtle`, `--kendo-color-border`, `--kendo-color-border-alt`,
  `--kendo-color-base`, `--kendo-color-base-subtle`, `--kendo-color-base-hover`,
  `--kendo-color-error`, and related tokens;
- radius: `--kendo-border-radius-base` (default `0.25rem`) drives `sm`, `md`, `lg`, `xl`,
  `full` etc.

Set the Genesis palette and radius on `:root`/`body` after the theme stylesheet, not only on
the designer container: Kendo widgets create popups/overlays outside the container (the
viewer interop comment explicitly warns that widgets generate elements outside the current
container).

What does not follow the variables:

- There is no dark theme in the package (no `prefers-color-scheme`, `.k-dark` or
  `[data-theme]` rules). Dark mode means supplying our own values for the tokens; the
  default tokens are light-only. The theme also uses modern relative-colour syntax
  (`oklch(from var(--kendo-color-app-surface) ...)`, `color-mix(...)`), so old browsers fail
  those definitions.
- Hardcoded colours remain outside variables in `webReportDesigner.min.css` (`#fff`,
  `#add8e6`, `#1e1e1e`, `#fafafa`, `#eb0249`, `#b90138`, plus several `rgba()` values) and
  in `telerikReportViewer.min.css` (`#7d7d7d`, `#1e1e1e`, `#e6e6e6`, `#fff`, `#eb0249`,
  `#b90138`, etc.). Inline data-URI SVGs hardcode `#232A36`, `#f35800`, `#ffffff` and
  `oklch(...)`, so a few icons/selection markers keep the old colours in dark mode.
- Some radii are hardcoded (`4px`, `6px`, `12px`, `16px`) instead of using the radius tokens.

## RTL and Arabic

**Not natively supported.** Neither `WebReportDesigner` nor `ReportViewer` exposes a
direction/locale option; the designer and viewer JS contain no RTL option or `dir` handling,
and the UI strings in the designer JS are English-only (report-content localisation is a
separate feature). Of the packaged CSS, only the Kendo theme stylesheet has RTL rules (161
`.k-rtl` / `[dir=rtl]` selectors); `webReportDesigner.min.css` and
`telerikReportViewer.min.css` have none and use physical `left`/`right` properties
throughout (118 `left:` and 89 `right:` in the designer stylesheet).

Setting `dir="rtl"` and the Kendo `k-rtl` class on the wrapper lets Kendo's own widgets
(dropdowns, pickers, scroll helpers) mirror, and Arabic report content renders RTL, but the
designer's own toolbox/properties/design-surface layout and the viewer chrome stay LTR, and
the designer UI labels remain English. Full Arabic RTL needs a Genesis wrapper stylesheet
overriding `.twd-*`/`.trv-*` positioning (or accepting partial RTL); this is the main gap
for #401.

## Not verified in this spike

- No live designer or viewer was rendered in a browser against a running reporting service;
  findings are from restored package assets, CSS/JS inspection, the Blazor component API and
  a build-time licence check. Visual dark-mode and RTL behaviour, PDF/XLSX output and the
  npm React viewer remain to be proven in #118/#401.
- Restore used the public Telerik feed, not the internal EGX mirror; the mirror must carry
  the Telerik packages plus the nuget.org transitive dependencies (`Telerik.Licensing`
  1.12.2, etc.).
