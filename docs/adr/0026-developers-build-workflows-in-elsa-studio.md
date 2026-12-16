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
- **Draft-only.** EGX maps realm roles to Elsa permissions (`permissions` claims) at the API boundary: Creator and Admin can read and save Drafts. Reviewer can read Drafts. All three roles can read the descriptors and feature metadata used by the designer. Publish and retract permissions belong to the Release Service Identity. Publish is held only by a platform service identity: the mechanism ADR-0035 describes as "a Reviewer (or Admin) imports and Publishes" is executed by the platform under that identity on the approving Reviewer's behalf; the acting-user linkage is Phase 1 work (#61). Amendment: Admin and Creator (not Reviewer) may also read running Workflow Instances (`read:workflow-instances`, `read:activity-execution`) in Studio's Instances page; Reviewer stays Drafts-only. Instance variables are live data, so this needs a data-safety review before wider use.
- **Save authorization.** Elsa 3.7.1 grants the save endpoint to callers with `write:workflow-definitions`. The spike checks `publish:workflow-definitions` against the same bound save request Elsa uses, before the handler can publish. Verify the upstream authorization before removing the guard during an Elsa upgrade.
- **Draft into a Release.** The spike exports the Draft JSON in a minimal Application Package. The Release Service Identity imports it as a Draft and Publishes in the production-like host. The Release manifest preserves the source Workflow Version and records the exact Elsa version-row ID that resolves it in the target. Elsa independently assigns its target sequence number. The Release row and manifest entry commit together.

`StudioDraftOnlyTests` runs a real Keycloak realm, PostgreSQL, the Elsa hosts and headless Chromium. A Creator signs in through Keycloak, adds an Activity in Elsa Studio and verifies that the exported Workflow remains a Draft. [Elsa fit, sections 7–8](../research/elsa-fit.md)

**Phase 1 update (#65):** the implementation replaces P2's realm-role simplification with the binding ADR-0015 model: the `egx-admins` group for Admin and per-Application Membership for Creator and Reviewer. No Keycloak realm-role mapping is used.

### Workflow Drafts belong to Applications through Elsa tenants

By owner decision, each Application id is also its Elsa TenantId. Studio resolves that tenant from the Application host on the server; a client-supplied tenant header or Definition id cannot switch the tenant. Creator edits require Creator Membership in that Application, while Reviewer is read-only.

Elsa filters its own tables by tenant in code, not through PostgreSQL row-level security. This is a deliberate exception to ADR-0005 for Elsa's tables. Reviewer Publish writes the Application's exact Workflow Definition ids and Versions into the same immutable Release manifest as its other Definitions; Rollback re-points the active Release and therefore those pins.

## Research

- [elsa-fit](../research/elsa-fit.md)
