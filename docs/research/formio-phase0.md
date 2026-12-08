# Form.io Phase 0 results (gate P4, issue #46)

Proves the Form.io OSS builder and renderer work with the internet blocked, in
Arabic RTL, themed through Bootstrap 5 variables, with custom JavaScript
impossible, plus .NET/browser parity on the supported validation subset and a
minimal custom Attachment component. Respects ADR-0003, ADR-0017, ADR-0021.

**Result: PASS.** No ADR-0003 reopening needed. Verified on
Form.io OSS 5.7.3, Bootstrap RTL 5.3.3 and Noto Sans Arabic 5.3.1.
[Dependency register](../dependency-register.md)

The spike page and its Playwright script were replaced by the real bundles in
issue #69 (`web/src/studio/`, `web/src/runtime/`). The proven pattern (noeval,
builder overrides, offline assets, RTL, theme variables) moved with it; the
validation harness in `web/src/forms/validationHarness.ts` is kept for #70.

## How the proof runs

- `web/src/forms/` (deleted in #69; see the real bundles in `web/src/studio/`
  and `web/src/runtime/`) mounted a Form.io **builder** and **renderer** in
  React 19 inside a `dir="rtl" lang="ar"` `.form-area`, with
  Bootstrap's official **RTL build** imported from npm (no CDN) and the
  Application Theme tokens mapped onto Bootstrap CSS variables
  (`themeTokens.ts` + `themeBridge.css`, ADR-0021). The styles are scoped to
  the Form surface and the builder's settings dialog.
- `web/tests/formio-offline.mjs` (Playwright, real Chromium; replaced by
  `web/tests/formio-bundles.mjs` in #69) served the Vite
  bundle with `vite preview`, **aborts every non-localhost request before it
  reaches the network**, and prints one JSON summary:
  offline facts, RTL facts, theme facts, noeval canaries, builder-lockdown
  facts, the Attachment component probe, and the corpus run. The proof
  opens the settings dialog, drags a Text Area into the Form and saves it,
  and mounts every supported palette component under the network block.
- `src/EgxGenesis.Api.Tests/Spikes/Formio/` runs that script from `dotnet test`
  and turns the summary into the six acceptance criteria.
- `forms/validation-cases.json` is the shared parity corpus (31 cases:
  required, minLength, maxLength, pattern, email format, min, max, date
  validity). The cases include unchecked boxes, empty selections, whole-field
  patterns, and both Day orders. It runs against the real Form.io renderer in Chromium (canonical
  rule keys come from Form.io's own error catalog,
  `@formio/core` `process/validation/i18n/en.js`) **and** against
  `src/EgxGenesis.Forms/FormValidation.cs`, the .NET translator ADR-0017
  requires. `FormValidationConformanceTests` proves the .NET side; the browser
  side runs in the offline script. Any disagreement blocks a Release.

## Findings (all verified against 5.7.3 sources and the passing proof)

1. **`options.noeval` alone does not disable evaluation.** `Component.evaluate`
   in `@formio/core` never forwards form options into `Evaluator.evaluate`,
   and `Component.doValueCalculation` calls it unconditionally. The only
   reliable kill switch is the exported singleton:
   `Utils.Evaluator.noeval = true` (`web/src/forms/lockdown.ts`). Both are set.
   The JavaScript canaries stay unset with the global flag on while supported
   validations still fire. Form.io has separate declarative logic paths. The
   builder omits those controls, and the Phase 2 Publish allowlist will
   enforce the schema boundary.
2. **Monkey-patching `editForm` statics does not survive `Formio.use`.** Plugin
   registration re-registers component classes and wipes own properties. The
   durable lockdown is Form.io's supported per-type builder option
   `editForm.<type>`: entries merge by key (`Components.EditFormUtils.unifyComponents`)
   and `ignore: true` drops the panel or tab. Overrides can add or remove
   properties but **cannot replace** existing ones.
3. **The builder uses an explicit palette.** Built-in groups are disabled.
   The supported component list drives both the sidebar and edit-form
   overrides, and the proof checks the actual sidebar types. Date/Time is
   excluded because its calendar fetches CDN assets. Day remains available
   for date entry. The Select settings support locally defined choices.
4. **The edit modal pulls ACE from `https://cdn.form.io` by default** — an
   offline breaker shipped inside the OSS builder. The offending fields
   (Description, Tooltip, Widget Settings, Input/Display Mask, plus the
   Logic/Calculated/Custom-Validation panels and the Form.io-server
   `serverOverride`) are removed in `lockdown.ts`: they are CDN dependencies
   and markup/mask/widget features outside the ADR-0017 subset anyway. After
   lockdown, the modal makes **zero** external requests. The entire
   Conditional tab is removed alongside the Logic tab.
5. **`Formio.use` custom components work offline and in RTL.** The minimal
   Attachment component (`attachment.ts`, extends the textfield base,
   registered as `attachment`) renders with its Arabic label in an RTL input
   and appears in the builder palette. Form.io's premium File component is
   excluded from the palette (ADR-0050).
6. **Day components store month-first or day-first strings.** The .NET
   validator reads the Form's Day First setting and checks calendar validity,
   including leap years. The spike supports Days with all three parts.
7. **Email parity mirrors Form.io's own regex** (`@formio/core`
   `validateEmail`, a standard stackoverflow-derived pattern), not
   `MailAddress`, so both sides accept/reject the same addresses.
8. **Theme fonts must be set on the form area itself.** Bootstrap resolves
   `body { font-family: var(--bs-body-font-family) }` at the `:root` value,
   so a custom property on `.form-area` does not re-resolve inherited fonts.
   `formArea.css` sets `font-family` on `.form-area` (and the bridge maps the
   button variables). The proof confirms the browser loads the bundled
   Noto Sans Arabic face and applies its font family to the Form.
9. **Bootstrap 5.3 buttons do not follow `--bs-primary` at runtime** —
   `.btn-primary` compiles its own `--bs-btn-bg`. The once-written bridge
   stylesheet (`themeBridge.css`, anticipated by the form-engines research)
   maps the theme tokens onto those variables; the proof asserts the rendered
   button background equals the token (ADR-0021).

## Known limitations (tracked, not blockers)

- **The RTL check exercises Bootstrap's mirrored layout.** Its start-margin
  utility adds a right margin inside the Arabic Form and contributes no
  margin outside it. Visual typography review belongs to Phase 2 template work.
- **Only the subset components are locked down** (the palette in
  `lockdown.ts`). Layer 3, the Publish allowlist that walks schemas
  server-side, is the real backstop and is Phase 2 work (ADR-0017).
- **jsdom cannot host @formio/js** (inputmask and friends need real browser
  APIs), which is why the corpus runs in Chromium, not vitest. The vitest
  suite covers the pure token mapping instead.

## Reproducing

```
scripts/build.sh
npm exec --prefix web --no -- playwright install --only-shell chromium
node --test web/tests/formio-bundles.mjs   # Studio + Runtime bundles, offline
dotnet test src/EgxGenesis.slnx --filter "FullyQualifiedName~Form"
```
