# EGX Genesis

Enterprise-grade, self-hosted, full-stack low-code platform for the Egyptian Exchange (EGX). Authorized staff build and publish many independent business **Applications** (workflows, forms, pages, grids, dashboards, runtime REST endpoints) without a custom deployment per app.

**Status: Phase 1 (foundation).** The Phase 0 gate passed (issue #54); spike code under `Spikes/` is reference only (see `docs/plan/parallel-lanes.md`). Build what the current issue asks for, in the phase order of spec §6.

## Sources of truth

Read in this order before proposing or changing anything:

1. `GLOSSARY.md`: canonical domain vocabulary. Use its terms in issues, code, tests and docs.
2. `docs/adr/`: architectural decisions. Accepted ADRs are binding; `proposed` ones are still open. Flag any change that contradicts one.
3. `docs/spec/egx-genesis-architecture-v1.md`: the architecture and phased delivery plan (Phases 0–6), summarising the ADRs.
4. `enterprise-low-code-platform-specification-v0.3.md`: the original vision, background only; superseded where it differs.

Open stakeholder sign-offs and facts are listed in the architecture spec §11. Don't silently decide them in code; raise them as issues.

## Proposed stack

.NET 10 modular backend + worker · Elsa Workflows 3 (Elsa Studio as the workflow designer) · React / TypeScript (Vite SPA, .NET BFF) · Tailwind + shadcn/ui · Form.io frontend packages · TanStack Table · Puck · ECharts · Telerik Reporting (EGX-owned licence) · PostgreSQL · Keycloak (OIDC) · OpenTelemetry · plain Docker Compose on-prem (ADR-0044). Exact versions and licences are verified and pinned in Phase 0 (architecture spec §7).

## Platform invariants

Every change must hold these. They come from the spec and ADRs; breaking one needs a new ADR.

- **Backend is authoritative.** UI visibility is never authorization or validation. Re-validate and re-compute on the server.
- **Deny by default.** Every runtime API checks application, record, field and operation permissions server-side.
- **Application scope everywhere.** App-owned data carries `application_id`; Applications interact only through published Endpoints (ADR-0012). Include app identity in cache keys, messages and storage prefixes.
- **No arbitrary code outside Workflows.** No custom JS/HTML/CSS in Forms, Pages or Themes; Data Operations use parameterized SQL only. Elsa Workflow expressions are allowed because Creators are developers (ADR-0026), and are reviewed before Publish.
- **Releases are immutable; instances are pinned.** A running Workflow Instance keeps its versions after newer releases publish.
- **`Records` is the only path to Business Records** (ADR-0001, ADR-0047). Field permissions and Partner scoping are enforced there.
- **Elsa alone advances workflows.** The platform never moves the graph forward independently.
- **Idempotent, durable side effects.** Idempotency keys, optimistic concurrency, transactional outbox. Never auto-retry non-idempotent external writes.
- **Secrets by reference only.** Never in definitions, browser bundles, logs, audit or exported packages.
- **Privileged actions are audited** in the tamper-evident audit (ADR-0023).
- **Self-hosted and offline-capable.** No mandatory internet or SaaS dependency at runtime; bundle assets locally.
- **Free and open source only** (ADR-0050). No licence keys, revenue caps or per-developer fees. Check ADR-0050's list of paid traps before adding any dependency. The one exception is Telerik Reporting, which EGX already owns (ADR-0051).
- **Bilingual and accessible.** Arabic/English with RTL/LTR; target WCAG 2.2 AA.

## Working conventions

- Work is tracked as GitHub issues; one branch and one PR per issue, and the PR references its issue.
- Never commit to `main`. Every change — code, docs, tooling — goes on its own branch and reaches `main` only through a PR, reviewed by a human.
- A PR is not finished until its CI checks are green. Watch the run, read the failing job's logs, fix the cause on the branch and push again; a local pass on one machine is not proof.
- Building an issue: read `docs/agents/executor-guide.md` once, then follow the issue.
- Build in the phase order of the architecture spec §6, starting with the Phase 0 tests (§7).
- Before starting an issue, read its **Phase 0 reference** (in the issue, and the table in `docs/plan/parallel-lanes.md`): the result doc and the spike code. Reuse the proven pattern and the recorded findings; don't re-invent them and don't copy spike code as-is (its `shortcut:` comments mark known limits). The PR that replaces a spike deletes that spike's code and keeps the result doc. Findings that affect other open issues go into those issues.
- Tests: while iterating, run only your issue's tests (`dotnet test src/EgxGenesis.Api.Tests --filter "FullyQualifiedName~<YourClass>"`); before the PR, run the test classes your change can affect. CI runs the fast suite on PRs, split over several machines (#558), and `scripts/test.sh --all` on main. Add the `run-all` label only to a risky PR (Elsa, migrations, deployment, test infrastructure). Keep new tests fast: share fixtures per class, avoid fixed sleeps, and never depend on test order.
- New non-trivial logic ships with tests. Security-sensitive paths (authorization, isolation, idempotency) get explicit negative tests.
- Record hard-to-reverse, surprising, trade-off decisions as ADRs (`docs/adr/NNNN-slug.md`). Add resolved terms to `GLOSSARY.md` as they're agreed.
- Dates and times are UTC internally, localized for display. Money is EGP unless stated otherwise.

## Agent skills

### Issue tracker

Issues live in GitHub Issues on `adnanelhabashy/egx-genesis` (gh CLI). See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: root `GLOSSARY.md` + `docs/adr/`. See `docs/agents/domain.md`.
