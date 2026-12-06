---
status: accepted
---

# Creators are developers; Workflows are designed in Elsa Studio, published through EGX Genesis

The people who build Applications (Creators) are EGX developers, not business analysts. This replaces the spec's assumption (§1) that business staff design Applications.

Workflows are therefore designed in **Elsa Studio**, Elsa's own designer, instead of a custom React Flow designer. Developers may use Elsa's code expressions (C# or JavaScript) in Activities. This removes one of the largest custom builds for a two-person team.

Elsa Studio only saves **Drafts**. Going live always goes through EGX Genesis: a Reviewer approves, the Workflow Version joins a Release, and Workflow Instances pin to it (ADR-0006, ADR-0015). Elsa Studio's direct publish to production is disabled or blocked. Elsa Studio sits behind Keycloak, is reachable only by Creators, Reviewers and Admins, and runs only outside production (ADR-0035).

## Considered Options

- Custom React Flow designer with a no-code Activity catalogue: right for business users, unnecessary for developers.
- Elsa Studio now, custom designer later: builds twice.

## Consequences

- The "no designer code" invariant now covers Forms, Pages, Themes and Data Operations only; Workflow expressions are trusted developer code, reviewed like any Definition.
- Elsa Studio is a Blazor app: its look, Arabic RTL and Themes do not apply to it, which is acceptable for a developer tool.
- Whether Elsa Studio can be restricted to saving Drafts (and how its Draft is handed to the EGX Release) is verified in Phase 0 test P2; if it cannot, this decision is reopened.
- Workflow expressions run with the worker's privileges; a stolen Creator account can execute code in the worker, so Creator grants must be few and audited.

## Research

- [elsa-fit](../research/elsa-fit.md)
