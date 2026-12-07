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

## Phase 0 P2 result

P2 passed with Elsa Studio 3.7.1 (the pin already chosen for ADR-0050) and Keycloak 26.8; **ADR-0026 is not reopened.** [Issue #44](https://github.com/adnanelhabashy/egx-genesis/issues/44)

- **Login.** The studio host (Blazor, upstream's `Elsa.Studio.Host.Server` wiring with the OpenIdConnect provider) sits behind a Keycloak OIDC code flow with PKCE and pushed authorization requests. Creator, Reviewer and Admin realm roles enter; an authenticated user with no design-time role is bounced to the denied path (ADR-0015).
- **Draft-only.** EGX maps realm roles to Elsa permissions (`permissions` claims) at the API boundary: Creator/Admin get read+write on workflow definitions, Reviewer read only, and **no interactive role receives publish or retract** — neither through the publish endpoint, nor bulk publish, nor a save with `publish = true`. Publish is held only by a platform service identity: the mechanism ADR-0035 describes as "a Reviewer (or Admin) imports and Publishes" is executed by the platform under that identity on the approving Reviewer's behalf; the acting-user linkage is Phase 1 work (#61).
- **One gap found and closed.** Elsa 3.7.1's save endpoint checks only `write:workflow-definitions`, so a body with `publish = true` publishes without any publish permission (upstream added the extra check only after 3.8.0-rc2). The platform therefore fronts the save route and rejects `publish = true` for callers without `publish:workflow-definitions` (`BlockSaveWithPublish` in the spike). Upgrading Elsa later can drop that guard.
- **Draft into a Release.** `GET /workflow-definitions/{id}/export` returns the Draft as JSON. The platform imports it into the production-like host — import always saves a draft — and the service identity publishes it. The definition identity and the version-row id survive export and import, which is what instances pin to (ADR-0006). Elsa's import does **not** preserve the visible version number (a definition new to the target restarts at 1), so the Release import must map numbering itself (ADR-0035); this is recorded as a P2 finding for the import design.

Verification is `StudioDraftOnlyTests` (real Keycloak realm, real PostgreSQL, real hosts). [elsa-fit §7–8](../research/elsa-fit.md) records the observed API behaviour.

## Research

- [elsa-fit](../research/elsa-fit.md)
