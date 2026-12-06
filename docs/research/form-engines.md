# Form engine research: Form.io open-source frontend

Research for issue #4. Form.io is already chosen (ADR-0003) and its validations become server-side step constraints (ADR-0017). So this note checks whether the Form.io packages actually fit those ADRs. It does not reopen the choice. Alternatives (SurveyJS, JSON Forms, RJSF, Formily) were not researched because no showstopper turned up.

Checked on 2026-12-06 against the npm registry and the published package tarballs. File paths below point into each tarball (`package/lib/cjs/...`). The matching source lives in the [formio/formio.js](https://github.com/formio/formio.js), [formio/core](https://github.com/formio/core) and [formio/react](https://github.com/formio/react) repos. Re-check everything when versions are pinned in Phase 0.

## Summary

| Question | Answer | Confidence |
|---|---|---|
| License of renderer and builder | MIT. The builder ships inside `@formio/js`. No licence key is needed | Verified |
| Premium-only parts | `@formio/premium` uses a proprietary subscription licence with a licence key. We don't need it | Verified |
| Offline bundling | Possible, but by default it loads several assets from `cdn.form.io` and `cdn.jsdelivr.net`. Those have to be mirrored or overridden | Verified in source |
| React 19 | `@formio/react` 6.2.2 allows `react >=17` and is developed against React 19 types. We haven't run it | Likely, not run |
| Arabic RTL | Partial. No Arabic strings ship, and the form itself never sets `dir` | Verified in source |
| Tailwind / shadcn styling | No official Tailwind template exists. Default markup is Bootstrap 5 | Verified (npm) |
| Disable custom JS | `Evaluator.noeval = true` stops runtime eval and hides the JS panels. Other features need builder `editForm` overrides plus a Publish allowlist | Verified in source |
| .NET validation | No .NET library exists. Port a small subset from `@formio/core` and prove parity with a shared test corpus | Verified (NuGet search) |

## 1. Licences

| Package | Latest | Licence | Source |
|---|---|---|---|
| `@formio/js` (renderer + builder) | 5.7.3 | MIT | [npm](https://www.npmjs.com/package/@formio/js), `LICENSE.txt` in tarball |
| `@formio/core` (validation/processing) | 2.9.3 | MIT | [npm](https://www.npmjs.com/package/@formio/core) |
| `@formio/react` | 6.2.2 | MIT | [npm](https://www.npmjs.com/package/@formio/react) |
| `@formio/bootstrap` (default templates) | 4.0.6 | MIT | [npm](https://www.npmjs.com/package/@formio/bootstrap) |
| `@formio/premium` | 3.3.8 | "SEE LICENSE IN LICENSE": Form.io LLC term-based subscription agreement | tarball `LICENSE` |
| `@formio/vpat` (accessibility pack) | 2.9.8 | "SEE LICENSE IN LICENSE" (commercial) | [npm](https://www.npmjs.com/package/@formio/vpat) |
| `@formio/uswds` | 2.9.8 | OSL-3.0 (copyleft; avoid) | [npm](https://www.npmjs.com/package/@formio/uswds) |
| `@formio/protected-eval` | 2.0.0 | ISC on npm, but it is a sandboxed-eval plugin that brings back the JS we are banning | [npm](https://www.npmjs.com/package/@formio/protected-eval) |

- The builder (`WebformBuilder`) lives in MIT `@formio/js`. `Formio.license` / `setLicense` exist in `Embed.js`, but only the embed loader and premium modules use them. The OSS renderer and builder have no licence check (`lib/cjs/licenses/Licenses.js` is just a registry).
- Full transitive licence audit (`quill`, `dragula`, `choices.js`, `signature_pad`, `inputmask`, `tippy.js`, etc.) is **not done**. It belongs in Phase 0 (spec §18.2).

## 2. Premium / enterprise-only components

- The `@formio/premium` tarball contains Captcha, CodeReader, DataSource, DataTable, PremiumSignature, ReviewPage, Sketchpad and Tagpad (`lib/components`). The builder's default sidebar has an empty "Premium" group (`WebformBuilder.defaultGroups`). Hide it with `builder: { premium: false }`.
- [Form.io's premium page](https://help.form.io/userguide/form-building/premium-components) also lists **File**, **Nested Form** and **Custom** as premium and says a Library License key is required. Yet `file` and `form` components ship in MIT `@formio/js` (`lib/cjs/components/file`, `.../form`). **Unverified:** whether the docs mean extra premium behaviour or are out of date. Ask Form.io or test before relying on them.
- File upload: OSS storage providers are `azure, base64, dropbox, googleDrive, indexeddb, s3, url` (`lib/cjs/providers/storage`). The `url` provider posting to our .NET BFF is the one that fits ADR-0028 (scanned, quarantined attachments). Nested Form loads its child by `src` from a Form.io server, so use our own components instead.
- Commercial-only, not needed: VPAT accessibility pack, protected-eval, the Form.io server/Enterprise platform.

## 3. Offline bundling (ADR-0010)

All external URLs go through `Formio.cdn` (`lib/cjs/CDN.js`). It defaults to `https://cdn.form.io` and has a pinned version per library: ace 1.4.12, bootstrap 5.3.3, bootstrap-icons 1.11.1, ckeditor 19.0.0, flatpickr-formio 4.6.13-formio.3, font-awesome 4.7.0, quill 2.0.0-dev.3, shortcut-buttons-flatpickr 0.4.0, moment-timezone `latest`. These loads happen at runtime:

| Feature | Loads from | Where |
|---|---|---|
| Date/time picker (`datetime`) | `cdn.form.io/flatpickr-formio/...` (JS, CSS, locales) and moment-timezone data | `widgets/CalendarWidget.js` |
| Rich text / JSON/JS editors in builder | `cdn.form.io/ace`, `/quill`, `/ckeditor` | `Component.js` (`requireLibrary`) |
| Embed loader (`Formio.createForm` via `Embed.js`) | Bootstrap, bootstrap-icons and font-awesome from `cdn.jsdelivr.net` | `Embed.js` |
| DateTime timezones list in builder | `{{options.cdnUrl}}/timezones.json` | `DateTime.edit.display.js` |
| Address component | Google Maps (`maps.googleapis.com`) | `providers/address/GoogleAddressProvider.js` |
| reCAPTCHA | Google | `components/recaptcha` |

What this means:
- Set `Formio.cdn.setBaseUrl('<internal mirror>')` (or `setOverrideUrl(lib, url)`) at startup, and serve the pinned files from our own static assets. `buildUrl` only appends version folders for `cdn.form.io` hosts, so a self-hosted mirror uses a flat `/<lib>/` layout.
- Import the npm packages directly (`@formio/js` + `@formio/react`) rather than the embed loader, so Vite bundles the JS and CSS. Bundle the icon font (bootstrap-icons or a replacement) locally.
- Ban Address (Google) and reCAPTCHA from the builder. Add a CSP and an egress check in CI so any missed CDN call fails loudly. **Not done:** a full network trace of builder and renderer with the internet blocked. Do it in the Phase 0 spike.
- Where to get the flatpickr fork (`flatpickr-formio`) offline is **unverified**. It is not on npm as `@formio/flatpickr`, so it may have to be copied from `cdn.form.io`.

## 4. React 19 and the frontend stack (ADR-0025)

- `@formio/react` 6.2.2 declares peer `react >=17`, `react-dom >=17`. Its devDependencies include `@types/react ^19` and `@testing-library/react ^16`. The README has a "Usage with Vite (especially for React 18 and 19)" section that needs only `@vitejs/plugin-react` ([README](https://github.com/formio/react#readme)).
- It still assigns `propTypes` on two components (`Errors`, `Report`). React 19 ignores these silently, so nothing breaks.
- The Next.js SSR caveat in the README (window globals, `dynamic(..., { ssr: false })`) doesn't apply: ADR-0025 picks a Vite SPA. Load `@formio/js` only in the **Studio** bundle for the builder. The Runtime bundle needs the renderer, which is still large. Bundle size is **not measured**.
- `@formio/js` is a DOM library, not React. It renders into a div and React only wraps it. So shadcn components cannot be used inside forms unless they are registered as custom components (the `ReactComponent` base class exists).

## 5. Arabic RTL and bilingual text

- Translations: `@formio/js` ships only `en` and `de` (`lib/cjs/translations`), and `@formio/core` ships only `en`. Arabic strings (validation messages, buttons, builder UI) must be supplied through the `i18n` / `language` options. `Webform.addLanguage` and `set language` call `i18next.changeLanguage` (`Webform.js`).
- Direction: `I18n.dir()` returns `rtl` for `ar`, but only `Select` and `Tags` use it to set `dir` on their inputs. The form container gets no `dir`. The host page must set `dir="rtl"` and load RTL-aware CSS. Bootstrap 5 has an official RTL build ([Bootstrap RTL docs](https://getbootstrap.com/docs/5.3/getting-started/rtl/)), and any custom template must use logical CSS properties.
- Bilingual labels: a Form schema stores one string per label. EN/AR labels have to go through Form.io translation keys or our own localised-text mechanism. This lines up with the Localised Text work (ADR-0038 draft in the main checkout, not on `main`). **Unverified:** how the builder edits per-language labels. The OSS builder has no translation editor UI.
- Date picker locale: flatpickr's `ar` locale is fetched from the CDN as `l10n/flatpickr-ar.js`, so it must be mirrored as well.

## 6. Styling under Themes (ADR-0021)

- Default templates are Bootstrap 5 (`@formio/bootstrap` 4.x, and `bootstrap` is a direct dependency of `@formio/js` 5.x). `semantic` and `uswds` templates exist too. **There is no `@formio/tailwind` on npm** (registry returns "Not found").
- Two options:
  1. Keep the Bootstrap markup and map Theme tokens onto Bootstrap 5.3 CSS variables (`--bs-primary`, `--bs-border-radius`, etc.) in a stylesheet we write once. This is the cheapest, but forms will look unlike the shadcn chrome around them.
  2. Write our own template pack (`Formio.use({ templates: { egx: {...} } })`, `lib/cjs/templates/Templates.js`) that outputs Tailwind classes driven by the same tokens as shadcn. This gives the best visual fit but is a real project: dozens of templates, kept in step with every Form.io upgrade. **Effort unverified.**
- Either way the platform owns the CSS, and form designers cannot add any (`customClass` in schemas should be allowlisted or rejected at Publish, as ADR-0021 requires).

## 7. Disabling custom JS, calculated values, conditional logic and templates (ADR-0017, ADR-0007)

Runtime switch: set `Formio.Utils.Evaluator.noeval = true` (or `new DefaultEvaluator({ noeval: true })` in `@formio/core`). With it on, `evaluator()` returns a no-op and warns "No evaluations allowed for this renderer". `interpolate()` falls back to plain `{{ data.path }}` substitution with no function calls, and the builder's **JavaScript** panels (custom default, calculated value, advanced conditional, custom validation) are hidden (`editForm/utils.js` → `javaScriptValue`). Source: `@formio/core/lib/utils/Evaluator.js`, `@formio/js/lib/cjs/utils/Evaluator.js`.

What `noeval` does **not** cover:
- **JSONLogic panels stay visible** for calculated value, conditional and validation. JSONLogic is not arbitrary code, but ADR-0017 still rejects calculated values and Form.io conditionals.
- **Simple conditional** (`conditional.show/when/eq`) and the **Logic** tab (triggers/actions) remain in the builder.
- **EditGrid row templates** and other template fields still show if `protectedEval` is on (it isn't for us).
- **Raw JSON editing**: components without a registered class open as a JSON editor (`WebformBuilder.editComponent`, `isJsonEdit`), and the schema can be edited by hand anyway.
- **Date limits**: `widget.minDate` / `maxDate` may contain a `moment(...)` expression that `getDateSetting` runs through the evaluator (`@formio/core/lib/utils/date.js`). Only ISO literals should be allowed.

Recommended layers, all needed:
1. Runtime and builder: `noeval = true` globally, so even a smuggled script is a no-op in the browser.
2. Builder UI: `builder` option to hide disallowed components and groups (premium, address, recaptcha, html/content with raw HTML…). Per-type `editForm` overrides to `ignore: true` the `logic` tab, conditional panels, calculated/custom default value, custom validation and `customClass` (override mechanism: `WebformBuilder.editComponent` reads `options.editForm.<type>`, and `editForm/utils.js` filters `ignore`).
3. Publish (authoritative): walk the schema and reject any key outside an **allowlist** of component types and properties (`calculateValue`, `customDefaultValue`, `customConditional`, `conditional`, `logic`, `validate.custom`, `validate.json`, template fields, non-literal `minDate`/`maxDate`, `customClass`, …). Use an allowlist, not a denylist: new Form.io versions add keys.

## 8. Translating the validation subset to .NET (ADR-0017)

**No .NET port exists.** A NuGet search for `formio` finds only ItEnterprise's Xamarin/MAUI renderers ([nuget.org search](https://www.nuget.org/packages?q=formio)), and nothing does server-side validation. Form.io's own server validates by running `@formio/core` in Node (`process/validation/rules`, split into `clientRules`, `evaluationRules`, `databaseRules`, `asynchronousRules`). ADR-0025 rules out Node in production, so the options are:

| Option | Verdict |
|---|---|
| Node sidecar running `@formio/core` | Contradicts ADR-0025 (no Node server in prod) and adds a runtime to operate. Reject |
| Transpile to JSON Schema, validate with a .NET JSON Schema lib | Possible for required/length/range/pattern, but email, date and "has value" semantics differ subtly from Form.io's. It adds a mapping layer without saving parity work |
| **Own .NET validators for the allowlisted subset** | Recommended. The subset is small, and the semantics can be copied from `@formio/core` |

Semantics to copy exactly (from `@formio/core` 2.9.3 `lib/process/validation/rules/*.js`):

| Form.io setting | Core rule | Behaviour to mirror |
|---|---|---|
| `validate.required` | `validateRequired` | Fails when `componentHasValue` is false. "Empty" is type-specific (empty string, empty array, unchecked, all-false selectboxes) |
| `validate.minLength` / `maxLength` | `validateMinimumLength` / `Maximum` | Text-like components only. Skipped when value is empty. Counts JS `string.length` (UTF-16 code units, same as .NET `string.Length`) |
| `validate.minWords` / `maxWords` | `validateMinimumWords` / `Maximum` | Word split rule must match. Leave out of the subset unless needed |
| `validate.min` / `max` | `validateMinimumValue` / `Maximum` | Number components. `parseFloat` of strings, inclusive bounds, skipped when null. Use `decimal` on the server, and keep money out of Form.io numbers (ADR-0007) |
| `validate.pattern` | `validateRegexPattern` | JS `new RegExp('^' + pattern + '$')`, no flags. Skipped when empty. Custom `patternMessage` |
| `type: email` | `validateEmail` | Fixed regex, copy it verbatim. Skipped when empty |
| `datetime` `widget.minDate` / `maxDate` | `validateMinimumDate` / `Maximum` | Inclusive. `startOf('day')` unless `enableTime`. Values compared via dayjs. Store and compare in UTC (AGENTS.md) |
| `day` min/max year | `validateMinimumYear` etc. | Only if `day` is in the allowlist |

Parity risks:
- **Regex dialect**: JS and .NET regex differ (Unicode classes, `\d`, lookbehind, named groups). At Publish, limit patterns to a portable subset, compile them in both engines, run each with a match timeout (ReDoS), and test them against a corpus.
- **Hidden components**: Form.io skips validation for conditionally hidden fields. With ADR-0007, visibility comes from Rules, so the server validator must take visibility from the .NET Rule evaluator, not from the browser.
- **Proof of parity**: keep a JSON corpus of (schema, submission, expected errors). Run it in CI through `@formio/core` (Node is fine at build time) and through the .NET validators, and fail on any difference. This is the test ADR-0017 asks for.
- Plain .NET options for the validator code itself: hand-written validators or FluentValidation. FluentValidation's licence and version are **not checked** here.

## ADRs put at risk

- **ADR-0021 (Themes, shadcn look)**: highest risk. Form.io outputs Bootstrap markup, and no Tailwind template exists. A custom template pack is real, ongoing work, and Bootstrap with token-mapped variables will look different from the rest of the UI. Needs an owner decision.
- **ADR-0010 (offline)**: holds, but only with deliberate CDN overrides, local fonts and icons, a flatpickr-formio mirror, banned Google-backed components and an egress test.
- **ADR-0017 / ADR-0007**: holds, but `noeval` alone is not enough. JSONLogic, simple conditionals, the Logic tab and JS-expression date limits still need the builder overrides plus a Publish allowlist.
- **ADR-0003 / ADR-0028**: the licence holds (MIT). But Form.io's docs list File and Nested Form as premium, so it must be confirmed that the OSS `file` component with the `url` provider is free to use.

## Not verified

Transitive licence audit. An offline network trace. A React 19 + Vite runtime test. Bundle size. Effort for a Tailwind template pack. Builder support for bilingual labels. The flatpickr-formio source. The File/Nested Form premium ambiguity.
