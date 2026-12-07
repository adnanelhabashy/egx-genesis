# Rule evaluator parity: TypeScript and .NET

Research and gate result for issue #47 (Phase 0 gate P5, ADR-0007). Implemented 2026-12-07.

**Result: P5 — PASS.** One shared conformance corpus runs against both evaluators on every change (in CI through `scripts/test.sh`), covering decimal money, dates and nulls. JavaScript floating point is never used for money.

## What was built

- `rules/conformance-cases.json` — the single shared corpus: rule AST, data, expected value or error.
- TypeScript evaluator: `web/src/rules/evaluator.ts`, suite `web/src/rules/evaluator.conformance.test.ts` (vitest).
- .NET evaluator: `src/EgxGenesis.Rules/RuleEvaluator.cs`, suite `src/EgxGenesis.Api.Tests/RuleConformanceTests.cs` (xunit).
- decimal.js 10.6 (MIT) does exact decimal arithmetic on the TS side; `System.Decimal` on the .NET side. No JS `number` for money anywhere in the evaluators.

## Rule format (the semantics the corpus pins)

Values are tagged JSON unions: `null`, `bool`, `decimal` (plain decimal string, no exponent), `string`, `date` (`YYYY-MM-DD` calendar date, validated), `list`. A Rule node is `{ "lit": value }`, `{ "field": "dotted.path" }` or `{ "op": name, "args": [...] }`.

Ops: `eq`, `ne`, `lt`, `lte`, `gt`, `gte`, `and`, `or`, `not`, `is_null`, `empty`, `in`, `add`, `sub`, `mul`, `div`, `if`.

Semantics, identical in both evaluators:

- **Fields:** dotted paths over objects of tagged values. A missing key, a null value, or traversal through null yields `null`; traversing through a scalar is an error.
- **Decimal:** `add`/`sub`/`mul` are exact. `div` quantizes to 8 decimal places, half-even (matches EGP practice for rates). Comparisons are exact and numeric, so `1.0 == 1`. A `decimal` literal must be a plain decimal string (`1e3` is rejected).
- **Dates:** comparison and equality are calendar-date based; a date never equals a string that merely looks the same. Invalid calendar dates (`2026-13-40`, `2023-02-29`) are rejected at literal parse — the TS side validates manually rather than via `Date.UTC`, which silently maps years 0–99 to 1900+year and would diverge from `DateOnly.TryParseExact` for years below 1000.
- **Nulls:** `eq`/`ne` are null-aware and never error on type mismatch — null equals only null, and different types are simply unequal. Ordered comparison, arithmetic, boolean ops and `if` conditions with null are rule errors (fail closed). `is_null` takes any value; `empty` is true for null, `""` and `[]` — untagged JSON `null` and tagged `{"t":"null"}` behave identically.
- **Strings:** ordinal comparison only (UTF-16 code units, no case folding), matching `StringComparer.Ordinal` and JS `<`. Arabic text compares and equals identically.
- **Booleans:** no truthiness coercion. `and`/`or` arguments must all be non-null booleans. `and`/`or` are **strict** — every argument is evaluated, so an error in an unused branch still errors (no short-circuiting). This is deliberate: the browser must not silently disagree with the server about which branch errored.
- **`if`:** the condition must be a non-null boolean; branches are **lazy** — only the taken branch is evaluated.
- **`in`:** scalar membership of a list by `eq` semantics (null-aware).
- **Errors:** any violation produces a rule error result. The corpus compares error *presence*, not messages (messages are free to differ per implementation).

Decimal outputs are canonicalized on both sides before comparison (plain notation, no trailing zeros), so the corpus pins `0.5` and never `0.50000000`.

## Parity evidence (the interesting cases)

- Half-even rounding both directions: `1.00000001 / 2 → 0.5` (even neighbor kept), `1.00000003 / 2 → 0.50000002` (odd neighbor rounds up).
- `0.1 + 0.2 → 0.3` and a 28-digit boundary addition (`0.999…9 + 1e-28 → 1`), where decimal.js needs `precision: 29` to match `System.Decimal`.
- `if` with a divide-by-zero in the untaken branch succeeds; with it in the taken branch errors; `and` with it in the *unused* branch errors (strictness proven).
- Cross-type `eq` (`"1"` vs `1`, date vs string) is false, never a crash; ordered comparison across types errors.
- `decimal.js` is configured once at module load: `precision: 29, rounding: ROUND_HALF_EVEN` — the two settings that keep it aligned with `System.Decimal` (28–29 significant digits, banker's rounding).

## Caveats and follow-ups (not blockers for P5)

1. **Overflow divergence beyond 29 significant digits:** `System.Decimal` throws on overflow while decimal.js silently rounds at precision 29. The .NET evaluator maps overflow to a rule error result, but a rule producing such an intermediate still fails on the server and silently rounds in the browser. A Publish-time result-scale cap should close this (it joins the ADR-0007 AST depth and node cap).
2. **Error messages are not compared**, only error presence. Tighten by adding stable error codes when the Rule editor needs them.
3. **Trusted functions are not implemented yet** (they come with the editor, Phase 1+); each must be implemented and conformance-tested in both evaluators when added.
4. **`instant` and `duration` types and date arithmetic** are deferred; only calendar `date` comparison is proven. "Now" remains a caller-supplied input by design (never read from the clock).
5. **Data tagging ambiguity:** a *field* literally named `t` holding one of the tag strings is indistinguishable from a tagged value. The real platform resolves leaves against the Data Model schema; the untyped JSON spike accepts this corner.
6. **Publish integration:** running each Rule's own test cases at Publish (ADR-0007) is Phase 1+ work; P5 proves the two evaluators agree on the shared corpus.

## Sources

- ADR-0007, `docs/research/rule-engines.md` (option research), decimal.js repo (MIT licence, `Decimal.set` semantics), .NET `System.Decimal` docs (scale 0–28, banker's rounding via `MidpointRounding.ToEven`).
