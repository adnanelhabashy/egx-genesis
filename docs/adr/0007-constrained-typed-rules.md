---
status: accepted
---

# One constrained Rule format, evaluated identically in browser and server

Business Rules use one typed, constrained Rule format with a visual editor, never arbitrary .NET or JavaScript expressions. Each Rule runs in two evaluators: TypeScript in the browser for instant feedback (show/hide, required, calculations) and .NET on the server, which is authoritative. Money, dates and nulls use explicit types with defined semantics; JavaScript floating-point numbers are never used for money.

Parity is enforced, not hoped for: every Rule carries test cases, and Publish runs them through both evaluators and blocks the Release on any disagreement.

## Rules versus Workflow expressions

Since Creators are developers who design Workflows in Elsa Studio (ADR-0026), logic is split by where it runs:

- **Workflow routing** (conditions, branches, Assignment logic) uses Elsa expressions; it runs server-only, so no browser parity is needed.
- **Rules** cover Form behaviour (show/hide, conditional required, calculations) and record validation, where browser parity matters.
- A business value used by both a Form and a Workflow (e.g. the director-approval threshold) must be a Rule, called from the Workflow through the **Evaluate Rule** Activity, so it is defined once. Reviewers check this before Publish.

**Run Data Operation** and **Evaluate Rule** are custom Elsa Activities registered by Platform Developers.

## Considered Options

- Server-only evaluation: one engine, but a round trip and lag on every conditional field.
- Form.io conditional logic in the browser plus our engine on the server: two languages, parity unprovable.
- JsonLogic: loose JS typing and float maths; JS and .NET libraries fail different compatibility cases.
- CEL: no decimal type, immature .NET and JS libraries; would need forks of two third-party libraries.
- Microsoft RulesEngine: .NET only, Dynamic LINQ with a past remote-code-execution flaw.

## Evaluator

Rules use a custom typed JSON Rule format with a small operator set (comparisons, and/or/not, in-list, empty, date comparison, arithmetic for calculations, registered trusted functions), evaluated by our own TypeScript and .NET evaluators. One shared conformance test suite runs against both on every change. Money is decimal, dates and nulls have defined semantics. The Rule editor writes the JSON; nobody types expressions.

Form.io does not evaluate Rules itself: a small adapter applies Rule results (visibility, required) to the Form. Because Form.io clears hidden fields by default, the server re-runs the same visibility Rules to decide which fields were really submitted.

## Consequences

Advanced behaviour is added only through developer-registered trusted functions implemented in both evaluators.

## Phase 0 P5 result

**PASS** ([issue #47](https://github.com/adnanelhabashy/egx-genesis/issues/47)). The TypeScript and .NET evaluators agree on the shared conformance corpus for decimal money, dates and nulls, run in CI; no JavaScript floating point for money. No change to this decision. [Results](../research/rule-evaluator-parity.md)

## Research

- [rule-engines](../research/rule-engines.md)
