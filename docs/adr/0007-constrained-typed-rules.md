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

## Consequences

The evaluator choice (JsonLogic, CEL or a custom language) is still open and waits for the rules engine research. Advanced behaviour is added only through developer-registered trusted functions implemented in both evaluators.
