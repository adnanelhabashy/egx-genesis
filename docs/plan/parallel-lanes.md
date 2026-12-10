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
5. Rows marked *new* came from the plan audit of 2026-12-09 and stay `needs-triage` until the owner confirms them.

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

## Phase 2: Core workflow (A 36 · B 39)

The plan audit of 2026-12-09 added the screens, links between features and management APIs the ADRs assume. Done rows stay for the record.

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#63 Record Store Entities~~ (done) | L | ~~#64 Elsa on two hosts~~ (done) | M |
| ~~#69 Form.io builder and renderer~~ (done) | L | ~~#65 Elsa Studio in dev/test~~ (done) | M |
| ~~#71 Rules~~ (done, PR #197) | XL | ~~#66 First Human Task~~ (done) | L |
| #190 Deny anonymous by default (*new*, bug, first) | S | ~~#67 Task Queues and outcomes~~ (done) | M |
| #172 Records: read one, update with revision (*new*) | M | ~~#68 Distinct-Actor Rule~~ (done, PR #169) | M |
| #184 Field types: date, date-time, decimal (*new*) | M | #195 Login tests leave Keycloak realms behind (*new*, bug) | S |
| #181 Audit in the action's transaction (*new*) | M | #193 CI secret scanning and vulnerability checks (*new*) | M |
| #171 Release manifest pins every Definition by key (*new*; blocks most below) | XL | #151 Speed up the two-host worker tests | M |
| #174 Application Roles and permissions (*new*, needs #171) | L | #173 Platform Activities in Elsa Studio (*new*) | S |
| #175 Data Model designer (*new*, needs #171) | M | #180 Arabic/English screens, accessibility CI (*new*; before the screens) | M |
| #199 Rules parity follow-ups from #71 (*new*) | M | #166 Requester's manager assignment | M |
| #74 Pinning and Admin bulk actions (needs #171, #73) | M | #70 Server-side Form validation | L |
| #182 History screens (*new*, needs B's #177, #179) | M | #72 Evaluate Rule Activity (needs A's #171 and B's #173) | S |
| #75 Internal Disclosure flow (last: integration and browser proof) | M | #176 Human Task step: Form, record, outcomes (*new*, needs A's #171, #172) | L |
| | | #177 Task Inbox page (*new*, needs #176) | L |
| | | #178 Entry Points: Form and schedule (*new*, needs A's #171, #172, #174 and #176) | L |
| | | #179 Studio shell and Admin screens (*new*, needs A's #171) | XL |

**Both:** #73 decision on cancelling instances (before #74).

## Phase 3: Partner-facing (A 15 · B 11)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #76 External Applications | M | #79 Attachments | L |
| #77 Partners and Partner Owner scoping | L | #80 Submission Points and Receipts | M |
| #78 Partner Administrators | M | #82 Notifications | M |
| #81 Localised Text | M | #83 Due Times, Reminders, Escalation | M |
| #185 Security headers and CSP (*new*, before #76) | M | #84 Delegation | M |
| #192 End sessions when access ends (*new*, before #76) | M | | |
| #85 Partner Disclosure flow | M | | |

## Phase 4: Integration and API (A 15 · B 23)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #86 First published Endpoint | L | #92 Data Sources and Secret References | M |
| #87 Idempotency | M | #93 Data Operations (Oracle, PostgreSQL) | L |
| #88 Personal API Tokens | L | #94 REST, SQL Server, SMTP Connectors | M |
| #89 Service Identities | M | #95 Retries and Incidents | L |
| #90 Step Endpoints | L | #96 Partner Endpoint gateway (needs A's #90) | M |
| #91 Asynchronous Endpoints | M | #186 Telemetry from the platform code (*new*; can start earlier) | M |
| | | #158 Form Lookups (needs #157, #93) | L |
| | | #159 Dependent Lookups (needs #158) | M |
| | | #160 Type-ahead Lookups (needs #158) | M |
| | | #97 API and integration demo | M |

**Both:** #157 decision on Form Lookups (amends ADR-0024; before #158).

## Phase 5: Builders and data (A 20 · B 16)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #98 Managed Table Entities | L | #101 Grids | L |
| #99 Migration planner | L | #102 Grid grouping and export | M |
| #100 Storage Mode switch | L | #103 Page builder | XL |
| #106 Custom domains | M | #104 Dashboards | M |
| #117 Reporting Views | L | #105 Themes and Layout Templates | M |
| #118 Telerik reports (needs B's #103) | L | #107 Builders demo | M |
| #183 Relationships between Entities (*new*, decision first) | L | | |

## Phase 6: Production readiness (A 8 · B 8)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #108 Application Packages | L | #109 PostgreSQL HA and backups | L |
| #111 Outage Notice | S | #110 Infrastructure baseline | L |
| #191 Retention and cleanup jobs (*new*, periods from #35) | M | | |
| #113 Keycloak upgrade routine | M | #187 Performance and load test (*new*, targets from the owner) | M |

**Both:** #112 move to GitLab, #114 pen test and runbooks, #115 pilot go-live.

## Phase 7: Plugins, post-MVP (A 3 · B 6)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #162 ADR: Plugins | S | #163 Code plugins: manifest, registry, per-Application enablement (needs #162) | L |
| #165 Content plugins: install an Application template (needs #162, #108) | M | #164 Code plugins: Connector, Rule function, Form component (needs #163) | L |

## Waiting for review or a decision

Merged on 2026-12-09: #144, #189, #170, #169 (closes #68), #197 (closes #71), #198. Only `main` is left.

- **#197 (Lane A, Rules):** the reviewer added commit 8063c94 before merge. A calculation with an empty or hidden input now gives an empty result instead of blocking the Form (null guard in the editor, a calculated value from the browser is never kept). The author should read it; see the PR comment.
- **#176 (Lane B):** when a Human Task completes, update the existing Business Record through `Records` (#172). Use the task's pinned Form Version to apply its Rules on the server before saving the update.
- **#199 (Lane A, *new*):** Rules follow-ups that #71 left open: overflow parity, one shared effects corpus for browser and server, stable error codes, date and duration arithmetic, a Publish warning when a Rule hides a field the Data Model requires. Needs triage.
- **Triage first:** #190, #77, #176 (security criteria); then the rest of the plan-audit issues.
- **Decisions:** #187 (load targets), #188 (archiving an Application), #194 (privacy sign-off), #196 (MFA, before #76), #73 (before #74), #157 (before #158).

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
- Both: confirm the plan-audit issues (#171–#186, #190–#193, #195, #199, swap `needs-triage` for `ready-for-agent`); decide #187 (load targets) and #188 (archiving an Application); get the privacy sign-off #194; decide MFA for privileged accounts #196 (before #76).
- Lane B owner: facts #38 (SOAP/queues, before #94), #39 (deadline rule, before #83), #40 (ICAP, before #110).

**Total weight (MVP, Phases 0–6):** Lane A 117 · Lane B 122. Lane B is heavier since the Lookup issues (#158–#160) were added; move one of them to lane A if that matters. Phase 7 (post-MVP) adds A 3 · B 6.
