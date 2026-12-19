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
- **Errors:** any violation produces a rule error result with a stable code (§ Issue #199). The corpus compares the code, never the message (messages are free to differ per implementation).

Decimal outputs are canonicalized on both sides before comparison (plain notation, no trailing zeros), so the corpus pins `0.5` and never `0.50000000`.

## Parity evidence (the interesting cases)

- Half-even rounding both directions: `1.00000001 / 2 → 0.5` (even neighbor kept), `1.00000003 / 2 → 0.50000002` (odd neighbor rounds up).
- `0.1 + 0.2 → 0.3` and a 28-digit boundary addition (`0.999…9 + 1e-28 → 1`), where decimal.js needs `precision: 29` to match `System.Decimal`.
- `if` with a divide-by-zero in the untaken branch succeeds; with it in the taken branch errors; `and` with it in the *unused* branch errors (strictness proven).
- Cross-type `eq` (`"1"` vs `1`, date vs string) is false, never a crash; ordered comparison across types errors.
- `decimal.js` is configured once at module load: `precision: 29, rounding: ROUND_HALF_EVEN` — the two settings that keep it aligned with `System.Decimal` (28–29 significant digits, banker's rounding).

## Caveats and follow-ups (not blockers for P5)

Caveats 1–4 are closed by issue #199 (see below). What remains:

1. **Trusted functions are not implemented yet** (they come with the editor, Phase 1+); each must be implemented and conformance-tested in both evaluators when added.
2. **`instant` is still deferred**; `date` and `duration` arithmetic landed in #199. "Now" remains a caller-supplied input by design (never read from the clock).
3. **Data tagging ambiguity:** a *field* literally named `t` holding one of the tag strings is indistinguishable from a tagged value. The real platform resolves leaves against the Data Model schema; the untyped JSON spike accepts this corner.
4. **Publish integration:** running each Rule's own test cases at Publish (ADR-0007) is Phase 1+ work; P5 proves the two evaluators agree on the shared corpus.

## Sources

- ADR-0007, `docs/research/rule-engines.md` (option research), decimal.js repo (MIT licence, `Decimal.set` semantics), .NET `System.Decimal` docs (scale 0–28, banker's rounding via `MidpointRounding.ToEven`).

## Issue #71: Rule Definitions, editor and Form.io adapter

The P5 engine now carries a Rule Definition, not just an expression. A Form stores its
Rule set at the schema root:

```json
{
  "key": "show-amount",
  "name": "Show amount",
  "kind": "visibility",
  "target": "amount",
  "expression": { "op": "eq", "args": [ ... ] },
  "tests": [
    {
      "name": "senior",
      "data": { "kind": { "t": "string", "v": "senior" } },
      "expect": { "value": { "t": "bool", "v": true } }
    }
  ]
}
```

`kind` is `visibility`, `required` or `calculation`; the expression is the same typed AST
the P5 corpus pins. Visibility and required expressions must produce a bool, a calculation
a decimal. The visual editor writes this JSON; the browser adapter
(`web/src/forms/ruleAdapter.ts`) applies the results to Form.io, and the server
(`src/EgxGenesis.Forms/FormRules.cs`) re-runs the same Rules over a submission. Hidden
fields are null for other Rules, so a child of a hidden parent does not see stale data
(#159); a Rule set that never settles is an error and the server rejects the write.

**Publish parity.** The editor computes every test's `expect` with the TypeScript
evaluator on each change. Publish re-runs those cases through the .NET evaluator and
blocks the Release on any difference (errors compared by code, values canonically).
The shared `rules/conformance-cases.json` still runs against both engines in CI, so an
operator-level divergence is caught before a Creator can record an expectation.

**Operator registry.** Both evaluators register operators in the same-named registry
(`RuleFunctions` / `registerRuleFunction`); built-ins cannot be replaced. Trusted-function
plugins (#164) add a function plus conformance cases on both sides.

**AST caps.** Publish rejects expressions deeper than 32 levels or larger than 256 nodes
(the depth cap joined with the P5 caveat), unknown operators, unknown Form fields and
calculation cycles. Calculation targets must be number components; one Rule per target.

## Issue #199: parity follow-ups from #71

Caveats 1–4 above closed here. Every change is pinned by the shared corpora, which run in CI
against both engines.

- **Arithmetic bounds.** `add`/`sub`/`mul`/`div` bound their result before returning:
  magnitude above `DECIMAL_MAX` (7.9e28) is `decimal_overflow`; a non-zero magnitude below
  `DECIMAL_MIN` (1e-28) becomes `0`, as `System.Decimal` does. Corpus case
  `decimal-overflow-add`.
- **Result-scale cap.** `RuleAst.MaxResultScale = 8`. Publish evaluates every field-free
  subtree and rejects a decimal result with more than 8 decimals ("result scale 16 exceeds
  8"), next to the depth (32) and node (256) caps.
- **Stable error codes.** `RuleResult` carries `(Code, Message)`; the codes are `type`,
  `missing_field`, `missing_function`, `arity`, `decimal_overflow`, `divide_by_zero`,
  `too_deep`, `too_many_nodes`, `invalid_definition` (`RuleErrorCodes.cs`,
  `web/src/rules/errorCodes.ts`). The corpus compares the code; each code has at least one
  case.
- **Caps during evaluation.** Both evaluators count the root at depth 1 and each argument at
  depth + 1, failing `too_deep` / `too_many_nodes`. The corpus `build` field generates the
  two families: `depth: 32` and `args: 255` pass, `depth: 33` and `args: 256` fail.
- **Date and duration functions.** `duration("PnDTnHnMnS")` (days, hours, minutes, seconds with
  up to 8 decimals; years, months and weeks are rejected) returns the seconds as a decimal.
  `date_add(date, seconds)` requires a whole number of days and returns the shifted date;
  `date_diff(from, to)` returns `(to - from)` in seconds. Anything outside years 0001–9999 is
  `type`. No new `RuleValue` type: a duration is a decimal count of seconds. Corpus cases
  `duration-days`, `duration-rejects-months`, `date-add-whole-days`, `date-diff-days`.
- **One effects corpus.** `rules/effects-cases.json` runs `FormRules.Effects` and
  `computeRuleEffects` over the same Form schemas and submissions, comparing hidden and
  required sets, calculated tagged values and `{rule, code}` errors
  (`FormRulesEffectsTests` / `effects.conformance.test.ts`).
- **Publish warning.** `FormRules.PublishWarnings` warns (`hidden_required_field`) when a
  visibility Rule can hide a field the Data Model marks required: a constant false never
  warns, anything else does. A warning, never a blocker.

## Issue #380: Detail Row aggregates

`RecordRuleValues` tags a Detail List field as a `list` of `row` values
(`{ "t": "row", "v": { "<sub-field>": <tagged value> } }`). A path over a row list projects
the remaining segment over every row: `lines.amount` is the list of each row's `amount`
(or `null` when a row omits it). Six functions run in both evaluators with these semantics:

- `sum(list)`: exact decimal sum, nulls skipped, empty list = `0`; non-decimal is `type`,
  overflow is `decimal_overflow`.
- `count(list)`: decimal count of non-null values, empty list = `0`.
- `min(list)` / `max(list)`: same-type ordered extreme (decimal, string ordinal, date,
  datetime), nulls skipped, empty/all-null = `null`, mixed types = `type`.
- `any(rows, field)` / `all(rows, field)`: the second argument is the row field name
  (string); null/missing predicate fields are skipped, a non-bool predicate is `type`,
  empty list gives `any = false` and `all = true`.

The conformance corpus pins each function and its edge cases; `FormRules` tags a
`datagrid` submission the same way so a computed header total is re-computed server-side on
save.

## Issue #269: an out-of-range decimal literal

`decimal.js` accepts a decimal literal beyond `System.Decimal` (for example `1e30` written
out plainly), so the browser editor computes with it; Publish already refuses the same Rule
— `RuleAst.Validate` parses every `lit` — with an error at `rules[<n>].expression`, so such a
Rule can never reach a Release (`Publish_rejects_a_decimal_literal_outside_the_server_range`).
The editor-only difference stands: a Creator sees the literal accepted until Publish blocks.
