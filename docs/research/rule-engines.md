# Rule expression engines: browser and .NET parity

Research for issue #9. Researched 2026-12-06 against primary sources (repos, specs, official docs). Context: ADR-0007 (one constrained Rule format, TypeScript and .NET evaluators, parity tests block Publish), ADR-0017 (Form.io conditional logic rejected at Publish), ADR-0003 (Form.io frontend only).

Items marked **[unverified]** were not confirmed against a primary source.

## Recommendation

1. **Custom typed Rule AST (JSON), our own TypeScript and .NET evaluators, one shared conformance corpus.** The visual editor writes the AST directly, so no text parser is needed. The operator set is small (comparison, boolean, arithmetic, `if`, `in`, null checks, date arithmetic, registered trusted functions), so each evaluator is small. We define decimal, date and null semantics ourselves instead of inheriting JavaScript ones.
2. **Runner-up: CEL** (cel-spec, cel-js or cel-es, and Celly on .NET), if a text syntax is wanted. It has the best spec and an official conformance suite, but no decimal type, so money would need a custom type in two third-party libraries, and the .NET implementation is new.
3. **Reject JsonLogic** as the semantic base: JavaScript-style coercion, floating-point arithmetic, and only about 66 to 70% conformance for the mainstream JS and .NET libraries. Its JSON prefix-tree *shape* is still a good model for our AST.
4. **Reject NCalc** (no maintained JS evaluator) and **Microsoft RulesEngine** (.NET only, C# lambda strings through Dynamic LINQ).

## Matrix

| | JsonLogic | CEL | NCalc | MS RulesEngine | Custom typed AST |
|---|---|---|---|---|---|
| JS evaluator | json-logic-js 2.0.5 (last release Jul 2024); json-logic-engine (active) | @marcbachmann/cel-js (active, "most of the spec"); @bufbuild/cel (beta); ChromeGG/cel-js archived | NcalcJS (9 stars, last push Jun 2024) | **none** | ours |
| .NET evaluator | JsonLogic.Net 1.1.11; json-everything `JsonLogic` | Celly (Apache-2.0, 1.0, created Jul 2026); Cel.NET (port of cel-java); TELUS `Cel` | NCalc (active, MIT) | RulesEngine 6.x (MIT) | ours |
| Shared spec | jsonlogic.com, loosely defined | cel-spec `langdef.md`, precise | none across ports | none | ours (we write it) |
| Shared conformance suite | json-logic/compat-tables (1,138 cases) | cel-spec conformance testdata | no | no | ours (shared JSON corpus) |
| Measured parity | json-logic-js 68.7%, JsonLogic.Net 66.3%, json-logic-engine 99.0% | Celly claims 2,456/2,456; JS libraries publish no score **[unverified]** | none | n/a | by construction, enforced in CI |
| Decimal / money | no; `+` and `*` use `parseFloat` (JS double) | no; `int64`, `uint64`, IEEE `double` only | .NET: `DecimalAsDefault` option; JS: double | `System.Decimal` (.NET only) | explicit `decimal` type: decimal library in TS, `System.Decimal` in .NET |
| Dates / time zones | none built in | `timestamp` (ns precision), `duration`, IANA zone accessors; cel-js returns JS `Date` (ms) | functions vary by port | full .NET `DateTime` | explicit `date`, `instant` and `duration`; "now" passed in, never read from the clock |
| Nulls | JS truthiness; `null == x` rules mimic JS | `null_type`; errors as values; `&&`/`||` absorb errors and are commutative | `AllowNullParameter` option | C# null semantics | we define them (three-valued or "null is not equal to anything") |
| Determinism | pure, but coercion differs per library | side-effect-free, terminating by spec | culture-dependent string compare by default | can call registered .NET methods | pure by construction |
| Sandboxing | no I/O; json-logic-engine `build()` uses global `eval` (CSP `unsafe-eval`) | non-Turing-complete; Celly has cost estimation and eval limits | custom functions only | Dynamic LINQ; past critical RCE (CVE-2023-32571) | no I/O; only registered functions |
| Trusted functions in both | `add_operation` (JS), `IRule` + `RuleRegistry` (json-everything) | `registerFunction` (cel-js), function decls (Celly) | `Functions[...]` (.NET) | `ReSettings.CustomTypes` | one registry, each function implemented and tested in both |
| Visual editor fit | good (JSON tree) | needs parser and unparser (Celly has an unparser) | text | text | best (the editor's own model) |

## Findings per option

### JsonLogic

- **Spec looseness.** json-logic-js implements `+` and `*` as `parseFloat(a) + parseFloat(b)`, `==` as JavaScript loose equality, and defers truthiness to a spec page because "different language interpreters define different behavior" ([logic.js](https://github.com/jwadhams/json-logic-js/blob/master/logic.js)). The json-everything .NET docs say its operations "tend to mimic the behavior of Javascript", including loose equality and type conversion ([docs](https://docs.json-everything.net/logic/basics/)).
- **Measured divergence.** The community compat tables run 1,138 cases: json-logic-js 782 (68.72%), JsonLogic.Net 754 (66.26%), json-logic-engine 1,127 (99.03%) ([compat tables](https://json-logic.github.io/compat-tables/); the .NET runner references `JsonLogic.Net` 1.1.11 in [JsonLogic.Tests.csproj](https://github.com/json-logic/compat-tables/blob/main/dotnet-tests/JsonLogic.Tests.csproj)). The two mainstream libraries fail different cases in arithmetic, comparison and truthiness, which is where Form behaviour lives. The json-everything library is not in the table, so its score is **[unverified]**. No .NET library near json-logic-engine's 99% was identified.
- **Money.** json-everything recommends `decimal` for code-built values and warns that a `double` can make `==` false ([docs](https://docs.json-everything.net/logic/basics/)), so .NET can be decimal-correct while the JS side stays double. That is a structural parity gap for money.
- **Extensibility.** JS `add_operation`; .NET `IRule` registered through `RuleRegistry.Register` (json-everything).
- **CSP.** json-logic-engine's compiled mode runs generated code through global `eval` ([compiler.js](https://github.com/json-logic/json-logic-engine/blob/master/compiler.js)), which needs CSP `unsafe-eval`. Its interpreted mode should avoid this **[unverified]**.

### CEL (Common Expression Language)

- **Spec quality.** `langdef.md` defines CEL as memory-safe, side-effect-free, terminating and gradually typed. It has precise error semantics: `&&` and `||` absorb errors and are commutative ([langdef](https://github.com/cel-expr/cel-spec/blob/master/doc/langdef.md)). An official conformance suite exists.
- **No decimal.** "CEL supports only 64-bit integers and 64-bit IEEE double-precision floating-point", with no implicit mixed-type arithmetic ([langdef, Numeric Values](https://github.com/cel-expr/cel-spec/blob/master/doc/langdef.md#numeric-values)). Money would need a custom `decimal` type plus operator overloads registered in both libraries, outside the conformance suite.
- **JS.** [@marcbachmann/cel-js](https://github.com/marcbachmann/cel-js) (MIT, zero dependencies, active) covers "most of the CEL spec" and returns integers as `BigInt` and timestamps as JS `Date`. `Date` has millisecond precision against CEL's nanoseconds, which is a parity edge. It supports `registerFunction`, `registerOperator` and `registerType`, plus parse-time limits. [@bufbuild/cel](https://github.com/bufbuild/cel-es) is Apache-2.0, labelled **beta**, and ships the cel-spec test data as a package. Neither publishes a conformance score **[unverified]**.
- **.NET.** [Celly](https://github.com/bsidio/celly) claims 100% of the cel-spec conformance suite (2,456/2,456, pinned commit), has no dependencies, supports plain .NET types, cost estimation and evaluation limits, and an AST unparser. It was created in July 2026 and has about 52 stars, so its maturity and bus factor are risks. Alternatives: [Cel.NET](https://github.com/rayokota/cel.net), a port of cel-java, and [TELUS cel-net](https://github.com/telus-labs/cel-net), which is protobuf-centric and uses `double` in its examples.
- **Time zones.** Timestamp accessors take IANA or fixed-offset zones. Browser (ICU) and server (OS or ICU tzdata) can ship different tzdata versions, which matters for Africa/Cairo, where DST was reinstated in 2023 **[unverified tzdata version]**.

### NCalc

- The .NET side is mature: an MIT library with options such as `DecimalAsDefault`, `AllowNullParameter`, `OrdinalStringComparer` and `OverflowProtection` ([ExpressionOptions.cs](https://github.com/ncalc/ncalc/blob/master/src/NCalc.Core/ExpressionOptions.cs)). The default string comparison is current-culture, which is a determinism trap, so we would need to force ordinal comparison.
- There is no credible JS evaluator. [NcalcJS](https://github.com/ThomasHambach/NcalcJS) has 9 stars and was last pushed in June 2024, with no shared test suite. Its decimal behaviour would be JS doubles. Rejected.

### Microsoft RulesEngine

- **.NET only, with no JS evaluator,** so it cannot meet ADR-0007's browser evaluator. Expressions are C# lambda strings compiled through System.Linq.Dynamic.Core ([README](https://github.com/microsoft/RulesEngine)).
- **Injection history.** System.Linq.Dynamic.Core 1.0.7.10 to before 1.3.0 had a critical RCE ([GHSA-w65q-jcmv-28gj / CVE-2023-32571](https://github.com/advisories/GHSA-w65q-jcmv-28gj)). RulesEngine 6.0.1 pins 1.6.7 ([csproj](https://github.com/microsoft/RulesEngine/blob/main/src/RulesEngine/RulesEngine.csproj)). Since 5.0.0, expressions may call methods only on registered types, but the predefined Dynamic LINQ types (`string`, `Math`, `Convert`, `DateTime`, `Guid`) stay reachable. Assembly scanning for `[DynamicLinqType]` is on by default ([type security model](https://github.com/microsoft/RulesEngine/blob/main/docs/explanation/type-security-model.md)). `DateTime.Now` being reachable breaks determinism. Rejected.

### Custom typed AST

- **Pros.** Semantics are ours: decimal, dates and nulls exactly as ADR-0007 requires. No dependency risk. The editor model equals the stored model. There is no string parsing, so there is no injection surface. Trusted functions come from one registry with paired implementations.
- **Cons.** We own two evaluators, a type checker and the spec. Mitigation: keep the operator set small, write one shared JSON conformance corpus (rule, input, expected output or error), run it against both evaluators in CI, and also run every Rule's own test cases at Publish (ADR-0007).
- **TS decimal.** A decimal library is needed (for example decimal.js or big.js; licence and offline bundling to verify **[unverified]**). There is still no native JS decimal. Fix precision and rounding in the spec (for example scale 2 or 4, half-even) so they match `System.Decimal`, whose maximum is 28 to 29 significant digits.
- **Dates.** Temporal reached TC39 Stage 4 in March 2026 ([TC39 notes](https://github.com/tc39/notes/blob/HEAD/meetings/2026-03/march-11.md#temporal-for-stage-4)). Browser coverage across the supported set needs checking **[unverified]**, so a polyfill may be needed. Prefer calendar `date` values and UTC `instant` values in Rules, with zone conversion done outside the Rule.

## Cross-cutting parity rules (apply whichever engine wins)

- **Decimal:** numbers in Rule data are transported as strings or exact JSON decimals, never parsed to JS `number` for money fields.
- **Clock:** `today` and `now` are context inputs supplied by the caller (server time in UTC, sent to the browser), never read inside the evaluator.
- **Nulls:** one documented table (null in comparison, arithmetic, `in`, string concatenation) is part of the conformance corpus.
- **Strings:** ordinal comparison only, with no culture-dependent case folding. Arabic text normalisation is out of scope unless a trusted function provides it.
- **Errors:** a defined error result (for example "rule error leads to field visible and validation fails closed on the server"), tested in both evaluators.
- **Limits:** maximum AST depth and node count, checked at Publish.

## How the Form.io renderer would consume Rule results

- Form.io natively supports Simple, JavaScript and **JSON Logic** conditionals, and field Logic whose Property actions can set Required, Disabled and similar ([Form.io docs](https://help.form.io/userguide/form-building/logic-and-conditions)). formio.js 5.7.0 and @formio/core 2.9.0 depend on `json-logic-js` ([formio.js package.json](https://github.com/formio/formio.js/blob/master/package.json)).
- **Do not compile Rules into Form.io conditionals**, even if JsonLogic were chosen. That would add a third evaluator (Form.io's bundled json-logic-js, with float arithmetic) outside our parity tests, and ADR-0017 already rejects Form.io conditional logic at Publish.
- **Do use a thin runtime adapter.** On renderer `change`, run the TS evaluator over the submission data, then for each component key apply the Rule outcome through the renderer API: `component.visible = …` (the Component class has a `visible` setter), toggle `component.component.validate.required` and re-validate, or set calculated values. Rules map to keys at Publish, so a Rule referencing a missing key fails Publish.
- **Hidden-field data must match on the server.** Form.io defaults `clearOnHide: true` ([Component.js](https://github.com/formio/formio.js/blob/master/src/components/_classes/component/Component.js)). The server must re-evaluate the same visibility Rules and discard or reject values for hidden fields, and skip "required" for them. Otherwise browser and server disagree on what was submitted (ADR-0029 receipts).

## Parity risk assessment

| Risk | JsonLogic | CEL | Custom AST |
|---|---|---|---|
| Arithmetic and money divergence | **High** (double vs decimal by library) | **Medium** (no decimal, custom type in two libraries) | **Low** (defined in our spec and corpus) |
| Coercion and truthiness differences | **High** (66 to 70% conformance) | Low (strict typing) | Low |
| Date and time zone drift | Medium (none built in, so ad hoc functions) | Medium (`Date` ms vs ns; tzdata skew) | Low to medium (tzdata skew only if zone functions are allowed) |
| Library maturity and abandonment | Medium (json-logic-js stale since 2024) | **Medium to high** (Celly 5 months old; cel-es beta) | Low (we own it; cost is engineering time) |
| Injection and sandbox | Low (except `eval` in the compiled engine) | Low | Low |

## Contradictions to flag

- **GLOSSARY "Rule"** lists routing, assignment, SLA and voting as Rule kinds. ADR-0007 says Workflow routing and Assignment logic use Elsa expressions and Rules cover Form behaviour, validation and shared business values. One of them should be reconciled.
- No accepted ADR is broken by the recommendation. ADR-0007 already lists "custom language" as an option, and choosing it fulfils its "evaluator choice still open" consequence. A new ADR should record the choice.

## Sources

- json-logic-js: https://github.com/jwadhams/json-logic-js
- json-logic-engine: https://github.com/json-logic/json-logic-engine
- JSON Logic compat tables: https://json-logic.github.io/compat-tables/ and https://github.com/json-logic/compat-tables
- json-everything JsonLogic docs: https://docs.json-everything.net/logic/basics/
- CEL language definition: https://github.com/cel-expr/cel-spec/blob/master/doc/langdef.md
- @marcbachmann/cel-js: https://github.com/marcbachmann/cel-js
- @bufbuild/cel: https://github.com/bufbuild/cel-es
- Celly: https://github.com/bsidio/celly
- Cel.NET: https://github.com/rayokota/cel.net
- TELUS cel-net: https://github.com/telus-labs/cel-net
- NCalc: https://github.com/ncalc/ncalc
- NcalcJS: https://github.com/ThomasHambach/NcalcJS
- Microsoft RulesEngine: https://github.com/microsoft/RulesEngine
- CVE-2023-32571 advisory: https://github.com/advisories/GHSA-w65q-jcmv-28gj
- Form.io logic and conditions: https://help.form.io/userguide/form-building/logic-and-conditions
- formio.js: https://github.com/formio/formio.js
- TC39 proposals: https://github.com/tc39/proposals
