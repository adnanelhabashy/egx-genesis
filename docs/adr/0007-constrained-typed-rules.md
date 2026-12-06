---
status: proposed
---

# Constrained, typed rules language instead of arbitrary expressions

Business Rules use a custom typed condition/action contract with a visual editor, not arbitrary .NET or JavaScript expressions. A general rules library alone is not a security sandbox, and the same Rule must evaluate identically in preview, UI and backend. Advanced behavior is added through developer-registered trusted functions. Microsoft RulesEngine may be evaluated as an implementation aid only if it can be constrained to this contract. Source: spec §8.
