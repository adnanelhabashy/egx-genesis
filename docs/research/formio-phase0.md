# Form.io Phase 0 results (gate P4, issue #46)

Proves the Form.io OSS builder and renderer work with the internet blocked, in
Arabic RTL, themed through Bootstrap 5 variables, with custom JavaScript
impossible, plus .NET/browser parity on the supported validation subset and a
minimal custom Attachment component. Respects ADR-0003, ADR-0017, ADR-0021.

**Result: PASS.** No ADR-0003 reopening needed. Verified on
@formio/js 5.7.3 + bootstrap 5.3.3 (npm, pinned in `web/package.json`;
licence audit in [dependency-licence-audit](dependency-licence-audit.md)).

## How the proof runs

- `web/src/forms/` is the spike page: a Form.io **builder** and **renderer**
  mounted in React 19 inside a `dir="rtl" lang="ar"` `.form-area`, with
  Bootstrap's official **RTL build** imported from npm (no CDN) and the
  Application Theme tokens mapped onto Bootstrap CSS variables
  (`themeTokens.ts` + `themeBridge.css`, ADR-0021).
- `web/tests/formio-offline.mjs` (Playwright, real Chromium) serves the Vite
  bundle with `vite preview`, **aborts every non-localhost request before it
  reaches the network**, and prints one JSON summary:
  offline facts, RTL facts, theme facts, noeval canaries, builder-lockdown
  facts, the Attachment component probe, and the corpus run.
- `src/EgxGenesis.Api.Tests/Spikes/Formio/` runs that script from `dotnet test`
  and turns the summary into the six acceptance criteria.
- `forms/validation-cases.json` is the shared parity corpus (21 cases:
  required, minLength, maxLength, pattern, email format, min, max, date
  validity). It runs against the real Form.io renderer in Chromium (canonical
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
   With the global flag on, custom JS/calculateValue/customConditional never
   run (canary stays `null` in the proof) while the supported validations keep
   firing — validation is not evaluation.
2. **Monkey-patching `editForm` statics does not survive `Formio.use`.** Plugin
   registration re-registers component classes and wipes own properties. The
   durable lockdown is Form.io's supported per-type builder option
   `editForm.<type>`: entries merge by key (`Components.EditFormUtils.unifyComponents`)
   and `ignore: true` drops the panel or tab. Overrides can add or remove
   properties but **cannot replace** existing ones.
3. **A flat `builder: { <type>: false }` palette override is silently ignored.**
   The supported shapes are `builder: { <group>: false }` (drops a whole
   group — Premium/File, Data) and `builder: { <group>: { components: {
   <type>: false } } }` (hides one palette item). `web/src/forms/lockdown.ts`
   curates the palette to the ADR-0017 subset plus our Attachment and layout
   containers, and the proof asserts the forbidden titles never appear.
4. **The edit modal pulls ACE from `https://cdn.form.io` by default** — an
   offline breaker shipped inside the OSS builder. The offending fields
   (Description, Tooltip, Widget Settings, Input/Display Mask, plus the
   Logic/Calculated/Custom-Validation panels and the Form.io-server
   `serverOverride`) are removed in `lockdown.ts`: they are CDN dependencies
   and markup/mask/widget features outside the ADR-0017 subset anyway. After
   lockdown, the modal makes **zero** external requests.
5. **`Formio.use` custom components work offline and in RTL.** The minimal
   Attachment component (`attachment.ts`, extends the textfield base,
   registered as `attachment`) renders with its Arabic label in an RTL input
   and appears in the builder palette. Form.io's premium File component is
   excluded from the palette (ADR-0050).
6. **Day components store `MM/DD/YYYY` strings** (`dayFirst` false) and reject
   dates beyond each month's real length including leap years
   (`@formio/core` `validateDay`). The .NET validator mirrors this, including
   the same `MM/DD/YYYY` parsing.
7. **Email parity mirrors Form.io's own regex** (`@formio/core`
   `validateEmail`, a standard stackoverflow-derived pattern), not
   `MailAddress`, so both sides accept/reject the same addresses.
8. **Theme fonts must be set on the form area itself.** Bootstrap resolves
   `body { font-family: var(--bs-body-font-family) }` at the `:root` value,
   so a custom property on `.form-area` does not re-resolve inherited fonts.
   `formArea.css` sets `font-family` on `.form-area` (and the bridge maps the
   button variables); the proof asserts the rendered input font starts with
   the theme's font.
9. **Bootstrap 5.3 buttons do not follow `--bs-primary` at runtime** —
   `.btn-primary` compiles its own `--bs-btn-bg`. The once-written bridge
   stylesheet (`themeBridge.css`, anticipated by the form-engines research)
   maps the theme tokens onto those variables; the proof asserts the rendered
   button background equals the token (ADR-0021).

## Known limitations (tracked, not blockers)

- **Tailwind scoping is future work.** No Tailwind is in the repo yet, so
  `formArea.css` imports Bootstrap RTL globally. When Tailwind lands (Phase 2
  UI), the import must be prefix- or shadow-scoped so it cannot clash — the
  placement is already isolated in `FormSpike.tsx`/`formArea.css`.
- **RTL is structural, not visual-QA.** The proof asserts computed direction,
  Arabic labels and the RTL build loading; a designer pass over Arabic
  typography belongs to Phase 2 (ADR-0021 template work).
- **Only the subset components are locked down** (the palette in
  `lockdown.ts`). Layer 3, the Publish allowlist that walks schemas
  server-side, is the real backstop and is Phase 2 work (ADR-0017).
- **jsdom cannot host @formio/js** (inputmask and friends need real browser
  APIs), which is why the corpus runs in Chromium, not vitest. The vitest
  suite covers the pure token mapping instead.

## Reproducing

```
scripts/build.sh
node web/tests/formio-offline.mjs        # prints the JSON summary, exit 0
dotnet test src/EgxGenesis.slnx --filter "FullyQualifiedName~Formio"
```
