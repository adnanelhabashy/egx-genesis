# Two parallel lanes

Two developers work in parallel. GitHub labels `lane:a` and `lane:b` are the source of truth; this page explains the split.

- **Lane A: Data, security and API.** Isolation, `Records`, Access, Endpoints, Managed Tables, reporting.
- **Lane B: Workflow, forms and operations.** Elsa, Human Tasks, Form.io, UI builders, integrations, infrastructure.

Weights: S = 1, M = 2, L = 3, XL = 5 (relative effort, not days). Each phase is balanced, so neither lane waits long at a phase boundary.

## How to work

1. Take the **next open row in your lane's table, top to bottom**, whose blockers are all closed. Tables are ordered by blockers, so issue numbers don't give the order (the 2026-12-09 audit issues #171+ come before older ones).
2. If your next issue is blocked by the other lane, take your next unblocked one, or help the other lane with the blocker.
3. Issues marked **both** are done together.
4. **Security fixes go first in any phase:** #190 (deny anonymous by default), and the security criteria in #77 (Partner scoping of Human Tasks), #176 (no default Accept), #87 (idempotency scoped to the caller) and #192 (end sessions when access ends).
5. An issue labelled `needs-triage` waits for the owner's confirmation; don't start it.
6. **#171, #179, #103 and #110 are trackers.** Take their children (#209–#213, #214–#219, #203–#205, #206–#208); close the tracker when the last child merges.
7. "needs" in a table lists blockers in the same phase, and decisions. The full list is at the top of each issue.

## Phase 0: Technical validation (A 14 · B 15) — done

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#42 P6 RLS isolation~~ | M | ~~#43 P1 Elsa narrow transaction~~ | L |
| ~~#47 P5 Rule evaluator parity~~ | M | ~~#44 P2 Elsa Studio drafts only~~ | M |
| ~~#48 P7 Migration planner (after #42)~~ | L | ~~#45 P3 Elsa on two hosts (after #43)~~ | L |
| ~~#49 P8 Dynamic API~~ | L | ~~#46 P4 Form.io~~ | L |
| ~~#52 Licence and version pinning~~ | S | ~~#50 P9 UI libraries + Telerik viewer~~ | M |
| ~~#53 Thin Disclosure slice (needs B's #43–#46)~~ | L | ~~#51 P10 Attachments~~ | M |

**Both:** ~~#54 Phase 0 gate review~~ (passed).

## Phase 1: Foundation (A 9 · B 10) — done

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#55 Module skeleton (first; blocks everything)~~ | M | ~~#57 Login on an Application subdomain~~ | L |
| ~~#56 Isolated database access~~ | M | ~~#62 Two-host deployment~~ | M |
| ~~#58 Tamper-evident audit~~ | M | ~~#59 Applications and Membership (needs A's #56, #58)~~ | M |
| ~~#60 Permissions in Access~~ | L | ~~#61 Publish and Rollback~~ | L |

## Phase 2: Core workflow (A 41 · B 30)

Weights count open work only. Done: #63, #64, #65, #66, #67, #68, #69, #71, #193, #195.

**Critical path:** #221 → #220 → #210 (after #209) → #174 → #176/#178 → #75. Most of the phase waits on it, so Lane B helps with it whenever its own next row is blocked.

| Lane A | W | Lane B | W |
|---|---|---|---|
| #190 Deny anonymous by default (bug, first) | S | #151 Speed up the two-host tests (first) | M |
| #221 Database migrations | L | #173 Platform Activities in Elsa Studio | S |
| #220 One transaction across modules, audit included (ADR first) (needs #221) | L | #166 Requester's manager assignment | M |
| #209 Definition tables and Drafts (needs #221) | L | #70 Server-side Form validation | L |
| #172 Records: read one, update with revision (needs #220, #221) | M | #180 Arabic/English screens, accessibility CI (needs #221) | M |
| #210 Manifest v2, one atomic Publish (needs #209, #220) | L | #72 Evaluate Rule Activity (needs #173, #209, #210) | S |
| #174 Application Roles and permissions (needs #209, #210, #220, #221) | L | #176 Human Task step: Form, record, outcomes (needs #70, #172, #173, #210, #220, #221) | L |
| #181 Audit in the action's transaction (needs #220) | M | #214 Studio shell and Drafts (needs #180, #209, #210) | L |
| #175 Data Model designer (needs #209) | M | #215 Admin area in the Runtime (needs #166, #174, #180, #209) | L |
| #211 Runtime reads Definitions by key (needs #210) | L | #177 Task Inbox page (needs #176, #180, #221) | L |
| #184 Field types: date, date-time, decimal | M | #178 Entry Points: Form and schedule (needs #172, #174, #176, #177, #209, #210, #221) | L |
| #213 Additive-only model changes at Publish (needs #210) | M | #216 Review screen (needs #210, #212, #214) | M |
| #212 Rollback across every kind (needs #210, #211) | M | #217 Releases and Rollback screen (needs #181, #212, #215) | M |
| #74 Pinning and Admin bulk actions (needs #73, #178, #210, #221) | M |  |  |
| #199 Rules parity follow-ups | M |  |  |
| #218 Keycloak redirect URI per Application (needs #215) | S |  |  |
| #219 Production build guard (needs #214, #215) | S |  |  |
| #182 History and audit search (needs #177, #215) | M |  |  |
| #75 Internal Disclosure flow (last: browser proof) (needs #70, #74, #172, #174, #175, #176, #177, #178, #180, #182, #184, #209, #210, #211, #214, #215, #216, #218) | M |  |  |

**Both:** #73 decision on cancelling instances (before #74).

## Phase 3: Partner-facing (A 17 · B 11)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #185 Security headers and CSP | M | #79 Attachments (needs #77) | L |
| #192 End sessions when access ends | L | #82 Notifications | M |
| #77 Partners and Partner Owner scoping | L | #84 Delegation (needs #192) | M |
| #81 Localised Text | M | #80 Submission Points and Receipts (needs #79) | M |
| #76 External Applications (needs #185, #192, #196) | M | #83 Due Times, Reminders, Escalation (needs #82, #192) | M |
| #78 Partner Administrators (needs #77, #82, #192) | L |  |  |
| #85 Partner Disclosure flow (needs #76, #77, #78, #79, #80, #81) | M |  |  |

## Phase 4: Integration and API (A 15 · B 22)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #86 First published Endpoint | L | #186 Telemetry (can start any time) | M |
| #87 Idempotency (needs #86) | M | #92 Data Sources and Secret References | M |
| #88 Personal API Tokens (needs #86) | L | #93 Data Operations (Oracle, PostgreSQL) (needs #92) | L |
| #89 Service Identities (needs #86) | M | #94 REST, SQL Server, SMTP Connectors (needs #38, #92, #93) | M |
| #91 Asynchronous Endpoints (needs #86, #87) | M | #95 Retries and Incidents (needs #93, #94) | L |
| #90 Step Endpoints (needs #86, #87, #88) | L | #96 Partner Endpoint gateway (needs #86, #88, #90) | M |
|  |  | #158 Form Lookups (needs #93, #157) | L |
|  |  | #159 Dependent Lookups (needs #158) | M |
|  |  | #160 Type-ahead Lookups (needs #158) | M |
|  |  | #97 API and integration demo (needs #87, #88, #90, #93, #94, #95) | S |

**Both:** #157 decision on Form Lookups (amends ADR-0024; before #158).

## Phase 5: Builders and data (A 20 · B 20)

#116 (Telerik licence) blocks #118, then #107, then go-live. ADR-0051's fallback is FastReport Open Source.

| Lane A | W | Lane B | W |
|---|---|---|---|
| #183 Relationships between Entities (decision first) | L | #203 Page schema and Component registry | L |
| #98 Managed Table Entities | L | #101 Grids (needs #98) | L |
| #99 Migration planner (needs #98) | L | #204 Page editor (Puck) (needs #203) | L |
| #117 Reporting Views (needs #98) | L | #205 Published Pages in the Runtime (needs #203, #204) | L |
| #106 Custom domains | M | #102 Grid grouping and export (needs #101) | M |
| #100 Storage Mode switch (needs #98, #99) | L | #105 Themes and Layout Templates (needs #205) | M |
| #118 Telerik reports (needs #116, #117, #204) | L | #104 Dashboards (needs #101, #203, #205) | M |
|  |  | #107 Builders demo (needs #98, #101, #102, #104, #105, #116, #118, #204, #205) | M |

## Phase 6: Production readiness (A 9 · B 13)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #222 Keycloak realm per environment | S | #206 Harbor and pinned images | M |
| #108 Application Packages (needs #222) | L | #109 PostgreSQL HA and backups | L |
| #111 Outage Notice (needs #34) | S | #207 Observability and alerts (needs #36, #206) | L |
| #113 Keycloak upgrade routine (needs #196, #222) | M | #208 Production hardening (needs #40, #206) | L |
| #191 Retention and cleanup jobs (needs #35) | M | #187 Performance and load test | M |

**Both:** #112 move to GitLab, #114 pen test and runbooks, #115 pilot go-live (the last issue: its body lists the proof for every acceptance criterion AC-01 to AC-20).

## Phase 7: Plugins, post-MVP (A 3 · B 6)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #162 ADR: Plugins | S | #163 Code plugins: registry (needs #162) | L |
| #165 Content plugins (needs #162, #163) | M | #164 Code plugins: contributions (needs #163) | L |

## Waiting for a decision

Every open issue now has the same short shape: Goal, Start here (files, first failing test, fast loop), steps with a check each, a test table with a time budget, and Done when. Anything marked *proposed* is not decided.

- **#197 (merged):** its author should read commit 8063c94; a calculation with an empty or hidden input now gives an empty result.
- **Triage first:** #190, #221, #220, #209, #210; then the other `needs-triage` issues.
- **#220:** its ADR must be accepted before code merges; it chooses how one transaction spans module database roles.
- **#172:** which Data Model Version governs a write when the record was created under an older one.
- **#176:** may a record be edited directly after its Workflow ends? Proposed: no.
- **#191:** may old audit rows ever be trimmed? ADR-0023 says audit rows are never deleted.
- **Decisions:** #73 (before #74), #196 (MFA, before #76), #157 (before #158), #183 (relationships), #187 (load targets), #188 (archiving an Application), #194 (privacy sign-off).

## Using ECC

ECC is optional tooling; an issue can be built without it. Each coding issue names its skills (at most three) and reviewers in its **ECC** line. Run the reviewer before opening the PR.

| Work | Build with | Review with |
|---|---|---|
| .NET | `tdd-workflow`, `csharp-testing`, `dotnet-patterns` | `csharp-reviewer` |
| Database | `postgres-patterns`, `database-migrations` | `database-reviewer` |
| Screens | `react-patterns`, `react-testing`, `frontend-a11y` | `react-reviewer` |
| Login, permissions, Partners, secrets, uploads, outbound calls | `security-review` | `security-reviewer` |
| Infrastructure | `docker-patterns`, `deployment-patterns` | `security-reviewer` |

The issue's test table and time budget win over ECC's general 80% coverage rule.

## Spike references (reuse, don't re-invent)

Each Phase 0 spike answered a design question. The later tickets below build the real feature:
read the result first, reuse the proven pattern, and carry the open items. **Bold** = the ticket
whose PR deletes the spike code. Spike code lives under `src/EgxGenesis.Api.Tests/Spikes/` unless noted.

| Spike | Result | Code | Reused by |
|---|---|---|---|
| P1 #43 Elsa completion | [ADR-0013 P1 result](../adr/0013-platform-owns-human-tasks.md#phase-0-p1-result) | Replaced by the [Human Task integration tests](../../src/EgxGenesis.Api.Tests/Workflows/HumanTaskRestartTests.cs) | #67 |
| P2 #44 Studio drafts only | [ADR-0026 P2 result](../adr/0026-developers-build-workflows-in-elsa-studio.md#phase-0-p2-result) | `StudioDraft/`, `src/EgxGenesis.StudioHost/` | **#65** |
| P3 #45 Elsa on two hosts | [ADR-0033 P3 result](../adr/0033-single-site-high-availability.md#phase-0-p3-result) | Replaced by the [worker integration tests](../../src/EgxGenesis.Api.Tests/Workflows/TwoHostElsaClusterTests.cs) | **#64**, #62 |
| P4 #46 Form.io | [formio-phase0](../research/formio-phase0.md) | real code: `web/src/studio/`, `web/src/runtime/`, `web/tests/formio-bundles.mjs`; `web/src/forms/validationHarness.ts` for #70 | #70, #79 (spike deleted by #69) |
| P5 #47 Rule parity | [rule-evaluator-parity](../research/rule-evaluator-parity.md) | real code: `src/EgxGenesis.Rules/`, `web/src/rules/`, `RuleConformanceTests.cs` | #71, #72 (build on it, nothing to delete) |
| P6 #42 RLS isolation | [rls-isolation](../research/rls-isolation.md) | `src/EgxGenesis.Api.Tests/RlsIsolationTests.cs` | **#56**, #60 |
| P7 #48 Migration planner | [migration-planner](../research/migration-planner.md) | `MigrationPlanner*.cs` | #98, **#99**, #100 |
| P8 #49 Dynamic API | [dynamic-api-dispatcher](../research/dynamic-api-dispatcher.md) | `DynamicApi*.cs` | **#86**, #87, #88, #96 |
| P9 #50 UI libraries | [ui-rtl-phase0](../research/ui-rtl-phase0.md) (report viewer blocked on Telerik licence, #116/#118) | `UiRtl/`, `Excel/`, `web/src/ui-rtl/` | **#101**, #102–#104, #118 |
| P10 #51 Attachments | [attachment-scanning](../research/attachment-scanning.md) | `Attachments/` | **#79** |
| #53 Thin Disclosure slice | [disclosure-slice](../research/disclosure-slice.md) | `Disclosure/` | **#75**, #178, #87 |
| #52 Licences | [dependency-licence-audit](../research/dependency-licence-audit.md), [register](../dependency-register.md) | — | every issue that adds a dependency |


## People tasks (chase, not code)

- Lane A owner: sign-offs #32–#37, Telerik licence #116.
- Owner: triage and the decisions listed above.
- Lane B owner: facts #38 (SOAP/queues, before #94), #39 (deadline rule, before #83), #40 (ICAP, before #110).

**Open weight (MVP, Phases 2–6, one lane only):** Lane A 102 · Lane B 96. Shared issues and decisions are extra. Phase 7 (post-MVP) adds A 3 · B 6.
