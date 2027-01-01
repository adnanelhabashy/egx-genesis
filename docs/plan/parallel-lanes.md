# Two parallel lanes

Two developers work in parallel. GitHub labels `lane:a` and `lane:b` are the source of truth; this page explains the split.

- **Lane A: Data, security and API.** Isolation, `Records`, Access, Endpoints, Managed Tables, reporting.
- **Lane B: Workflow, forms and operations.** Elsa, Human Tasks, Form.io, UI builders, integrations, infrastructure.

**Owners:** Adnan (`adnanelhabashy`) takes every Lane A issue; Hossam (`hossamhasanin`) takes every Lane B issue. Don't start an issue from the other lane; help with a blocker there only when its owner agrees (rule 2).

Weights: S = 1, M = 2, L = 3, XL = 5 (relative effort, not days). Each phase is balanced, so neither lane waits long at a phase boundary.

## Start now (2026-12-15)

Phases 0 and 1 are done. **Phase 2 is the current phase**; #75 is merged (2026-12-19), so **checkpoint 4 is reached** and is not yet walked. **Checkpoint 5 passed on 2026-12-21**: walked 2026-12-19 with four failures, all fixed (A4 #445, A5 #448, B4 #446, E5 #447), then A4, A5, B4 and E5 were re-walked in a browser on 2026-12-21 and pass ([results](../testing/checkpoint-05.md)). Lane B then ran #102, #104, #236 and #237 (all merged 2026-12-21; round 11), and #378 Data Grid Form component on 2026-12-23 (#473) and #238 Form component plugin kind on 2026-12-27 (#475). Also on 2026-12-27: #340 fixed (#462), the Personal API Token MFA claim #476 fixed (#477), and signed-out visitors now go to the login screen (#461); #97 API and integration demo merged (#479), and **checkpoint 7 passed on 2026-12-29** ([results](../testing/checkpoint-07.md)). Two security follow-ups were fixed by Lane B with the owner's agreement: #480 Partner Users are asked for a code at every login (#490) and #483 Personal API Token scopes are enforced (#491, 2026-12-29). By the owner's choice (2026-12-19, round 9) #85, #91, #100, #225, #222, #111 and #380 ran before checkpoints 4 and 5 were walked (all merged; checkpoint 6 is now reached too, none of 4 to 6 is walked or marked passed). By the owner's choice (2026-12-14), #204, #358, #360, #205 and #105 ran before that walk (all merged), and on 2026-12-15 Lane A's #363, #87, #244 and #89 (all merged). All coding issues are `ready-for-agent`. Free now:

| Lane | First | Also free |
|---|---|---|
| A (Adnan) | Checkpoint 4 is due (#75 merged 2026-12-19; walk it in a browser before more issues). Checkpoint 5 passed 2026-12-21 | Phase 4 is done (#97 merged 2026-12-27, #479). Security follow-ups #480 (#490) and #483 (#491) are done, taken by Lane B. Follow-ups to triage: #484, #513 (Report designer says saved too early). Phase 5 free: #379, #381 (#377 merged; #378 merged 2026-12-23). Phase 7 free: #165 Content plugins (#163 and #225 merged; #238 merged, so it ends checkpoint 10). #183 References between Entities is free (#160 merged 2026-12-20). Phase 6 free: #226 Import screen (#225 merged), #191 Retention and cleanup jobs (#91 merged). Follow-ups to triage: #337, #350, and, with no lane yet, #502 (Reporting View has no link in the Studio). From the checkpoint 8 walk: #518, #521, #522, #523. Next migration is 051 (050 #236, 049 #446, 045 #91, 046 #100, 047 #111, 048 #225; 043 #245, 044 #99; 038 is an unused gap) |
| B (Hossam) | **Checkpoint 8 is reached** (#107 merged 2026-12-30, #500): Claude walked it in a browser on 2026-12-31 and 2027-01-01: 33 of 46 steps pass and 13 wait for Lane A issues or the Telerik mirror, so it has not passed; its [guide](../testing/checkpoint-08.md) lists each step. Fixed for it (2026-12-30 and 2026-12-31): #501 Page roles (#507), #504 Grid filters (#510), #508 Page title (#511), #505 save messages (#512), #503 storage switch screens (#520), #524 defects from the walk (#525), #526 publish refused when a Workflow has no clear first step (#532), #533 read both data grid headers in one step in the a11y test (#534), #536 give the failover drill the integrations database setting (#537). #529, the missing Studio features, is done as #538 Grid search (#543), #539 rename and retire fields (#544), #540 totals over Detail Rows (#546), #541 two-language labels (#547) and #542 Form and Task Inbox on a Page (#548). #528 empty attachments is done too. Review now lists a Workflow changed in Elsa Studio (#527). The lost edits and display problems from the walk are fixed (#530). AC-20 is unproven without the Telerik mirror | Plugin kinds: #236 and #237 merged 2026-12-21; #238 Form component plugin kind merged 2026-12-27 (#475); with Lane A's #165 it ends checkpoint 10. #206 (blocked: its step 5 needs CI on a runner that reaches harbor.local, which conflicts with GitHub-hosted CI; owner decision needed). Follow-ups to triage: #319, #320, #321, #338, #339, #449, #464, #474, #478, #486, #492, #493, #498 (connector plugin settings). Done in round 13: #485 (#496), #468 (#497), #494 (#499), #107 (#500), none with a migration; #164 closed. CI follow-ups done: #487 test discovery memory (#488), #515 ws 8.23.4 advisory (#516), #533 data grid accessibility test race (#534). Next migration is 051 (050 #236, 049 #446, 039 #400, 040 #95, 041 #101, 043 #245, 044 #99; #102, #104, #237, #238, #233 and #96 took none; 038 is an unused gap; shared numbering) |

Read [`docs/agents/executor-guide.md`](../agents/executor-guide.md) once, then open your issue.

## How to work

1. Take the **next open row in your lane's table, top to bottom**, whose blockers are all closed. Tables are ordered by blockers, so issue numbers don't give the order (the 2026-12-09 audit issues #171+ come before older ones).
2. If your next issue is blocked by the other lane, take your next unblocked one, or help the other lane with the blocker.
3. Issues marked **both** are done together.
4. **Security fixes go first in any phase:** #190 (deny anonymous by default), and the security criteria in #77 (Partner scoping of Human Tasks), #176 (no default Accept), #87 (idempotency scoped to the caller) and #192 (end sessions when access ends).
5. Start only issues labelled `ready-for-agent`. A new issue without that label waits for the owner.
6. **Trackers are not work items.** Take the children and close the tracker when the last one merges: #78 (#242, #243); ~~#88~~ (closed); ~~#92~~ (closed); ~~#103~~ (closed); #108 (#224, #225, #226); #109 (#227, #228, #229); #110 (#206, #207, #208, #230, #231, #232); #158 (~~#233~~, #234, #235); ~~#164~~ (closed); #171 (#209, #210, #211, #212, #213); #179 (#214, #215, #216, #217, #218, #219); ~~#182~~ (closed); #376 master-detail, ADR-0057 (#377, #378, #379, #380, #381, ~~#382~~).
7. "needs" in a table lists blockers in the same phase. The full list is at the top of each issue.
8. **Test checkpoints.** When the last issue of a checkpoint (table below) merges, stop starting new issues until the checkpoint passes: run `scripts/test.sh --all`, walk every step of the draft `docs/testing/checkpoint-NN.md` in a browser on `main` with `scripts/try-it.sh`, correct the draft to what the screens really show and mark it "Run and checked" in `docs/testing/README.md`, and fix any failure first. The owner then runs the same document.
9. **Shared machine.** Never run `docker compose up` from a second worktree, and never `scripts/smoke.sh` while others test: both recreate the shared containers. Use `--no-recreate`, as `scripts/test.sh` and `scripts/try-it.sh` do.

## Test checkpoints

The owner tests the running system every few issues, so nothing waits until the end. Each checkpoint comes when a group of issues gives something new to see in the browser. How to start the system and the test users are in [`docs/testing/README.md`](../testing/README.md).

| # | After | You can test | Status |
|---|---|---|---|
| 1 | #190 | Login, Form Studio, Publish, Elsa Studio, no access without login | [done](../testing/checkpoint-01.md) |
| 2 | #177, #178 | Start a Form, the Human Task in the Task Inbox, complete it, the Business Record changes | [draft](../testing/checkpoint-02.md) |
| 3 | #214, #215, #216, #217 | Studio shell and Drafts, Admin area, Review screen, Releases and Rollback | [run and checked](../testing/checkpoint-03.md) |
| 4 | #75 | Phase 2 end: the Internal Disclosure flow end to end in the browser | [draft](../testing/checkpoint-04.md) |
| 5 | #79, #82, #243 | Partner administration screens, Partner scoping, Attachments, Notifications | [run 2026-12-19, not passed](../testing/checkpoint-05.md) |
| 6 | #85 | Phase 3 end: the Partner Disclosure flow | [draft](../testing/checkpoint-06.md) |
| 7 | #97 | Phase 4 end: Endpoints, tokens, Data Operations, Incidents (API and integration demo) | [passed 2026-12-29](../testing/checkpoint-07.md) |
| 8 | ~~#107~~ (merged 2026-12-30) | Phase 5 end: Managed Tables, Grids, Pages, Dashboards, Themes, reports (builders demo) | [walked 2026-12-31, not passed yet](../testing/checkpoint-08.md) |
| 9 | #248 | Phase 6 end: install and production from empty servers | [draft](../testing/checkpoint-09.md) |
| 10 | #165, #236, #237, #238 | Phase 7: plugins | [draft](../testing/checkpoint-10.md) |

## Gap review (2026-12-11)

After #190 showed gaps that its issue text did not name, every remaining issue was reviewed against the code and its blockers, and the fixes were written into the issues (Phases 2–3 by Kimi with real tries; Phases 4–7 by DeepSeek, then checked against the code by Kimi: 584 gaps kept, 16 dropped). Typical gaps: a test the change breaks, a database role without a grant, a blocker not listed, an "X or Y" left undecided. The recurring traps are now in [`docs/agents/executor-guide.md`](../agents/executor-guide.md).

Dependency decisions from the review:

- #166 before #176; #176 extends #166's `OpenTask` call with the Form, record and outcomes.
- #89 before #90; the "a Service Identity cannot act on a Step Endpoint" check moved from #89 to #90.
- #95 does not wait for #188: Incident actions continue on an archived Application, because running instances finish (ADR-0055).
- Moved between issues: #74's 409 withdraw branch to #80, #216's notification to #82, #218's archive step to #188.
- About 40 issues gained a blocker; the "needs" columns below follow the live issues.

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

## Phase 2: Core workflow (A 7 · B 7) — current

Weights count open work only. Done: #63, #64, #65, #66, #67, #68, #69, #70, #71, #72, #151, #166, #172, #173, #174, #175, #176, #177, #180, #181, #184, #190, #193, #195, #199, #209, #210, #211, #212, #213, #214, #215, #216, #218, #178, #220, #221, #239. Phase 3 done early: #241, #76, #77, #79, #80, #81, #82, #83, #84, #185, #192, #242, #243. Phase 4 done early: #90, #186, #86, #87, #89, #244, #246, #247. Phase 5 done early: #98, #377, #203, #204, #205, #105, #358, #360, #363, #101, #102, #104. Phase 6 done early: #227, #228. Phase 7 done early: #162, #163, #236, #237.

**Critical path:** ~~#221~~ → ~~#220~~ → ~~#210~~ (after ~~#209~~) → ~~#174~~ → ~~#176~~/~~#178~~ (after ~~#177~~) → #75. Most of the phase waits on it, so Lane B helps with it whenever its own next row is blocked.

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#190 Deny anonymous by default~~ | S | ~~#151 Speed up the two-host tests~~ | M |
| ~~#221 Database migrations~~ | L | ~~#173 Platform Activities in Elsa Studio~~ | S |
| ~~#220 One transaction across modules, audit included~~ | L | ~~#166 Requester's manager assignment~~ | M |
| ~~#209 Definition tables and Drafts~~ | L | ~~#70 Server-side Form validation~~ | L |
| ~~#210 Manifest v2, one atomic Publish~~ | L | ~~#180 Arabic/English screens, accessibility CI~~ | M |
| ~~#172 Records: read one, update with revision~~ | M | ~~#72 Evaluate Rule Activity~~ | S |
| ~~#174 Application Roles and permissions~~ | L | ~~#176 Human Task step: Form, record, outcomes~~ | L |
| ~~#181 Audit in the action's transaction~~ | M | ~~#214 Studio shell and Drafts~~ | L |
| ~~#175 Data Model designer~~ | M | ~~#177 Task Inbox page~~ | L |
| ~~#211 Runtime reads Definitions by key~~ | L | ~~#215 Admin area in the Runtime~~ | L |
| ~~#184 Field types: date, date-time, decimal~~ | M | ~~#178 Entry Points: Form and schedule~~ | L |
| ~~#213 Additive-only model changes at Publish~~ | M | ~~#216 Review screen~~ | M |
| ~~#212 Rollback across every kind~~ | M | ~~#217 Releases and Rollback screen~~ | M |
| ~~#74 Pinning and Admin bulk actions~~ | M | ~~#249 Read Record and Update Record Activities~~ | M |
| ~~#199 Rules parity follow-ups~~ | M |  |  |
| ~~#218 Keycloak redirect URI per Application~~ | S |  |  |
| ~~#219 Production build guard~~ | S |  |  |
| ~~#239 Record page and history~~ | L |  |  |
| ~~#240 Audit search and chain verification~~ | M |  |  |
| ~~#358 Studio, Review and Admin only on the platform domain (ADR-0020)~~ | M |  |  |
| ~~#75 Internal Disclosure flow (last: browser proof) (needs #358, #70, #74, #172, #174, #175, #176, #177, #178, #180, #184, #209, #210, #211, #214, #215, #216, #218, #239)~~ | M |  |  |

## Phase 3: Partner-facing (A 12 · B 11)

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#185 Security headers and CSP~~ | M | ~~#79 Attachments~~ | L |
| ~~#192 End sessions when access ends~~ | L | ~~#82 Notifications~~ | M |
| ~~#77 Partners and Partner Owner scoping~~ | L | ~~#84 Delegation~~ | M |
| ~~#241 Submissions and Attachment downloads on the record page~~ | M | ~~#80 Submission Points and Receipts (needs #79)~~ | M |
| ~~#81 Localised Text~~ | M | ~~#83 Due Times, Reminders, Escalation~~ | M |
| ~~#76 External Applications~~ | M |  |  |
| ~~#242 Partner administration API and access review~~ | L |  |  |
| ~~#243 Partner administration screens~~ | L |  |  |
| ~~#85 Partner Disclosure flow~~ (needs ~~#76~~, ~~#77~~, ~~#79~~, ~~#80~~, ~~#81~~, ~~#243~~) | M |  |  |

## Phase 4: Integration and API (A 16 · B 27)

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#86 First published Endpoint~~ | L | ~~#186 Telemetry~~ | M |
| ~~#87 Idempotency (needs #86)~~ | M | ~~#246 Data Sources, Secret References and the first OpenBao~~ | M |
| ~~#244 Token store, creation, list and revoke (needs #86)~~ | M | ~~#247 Egress guard for every outbound call (needs #246)~~ | M |
| ~~#245 Token status cache, Keycloak listener and the 5-minute bound (needs #244)~~ | M | ~~#93 Data Operations (Oracle, PostgreSQL) (needs #246, #247)~~ | L |
| ~~#89 Service Identities (needs #86)~~ | M | ~~#94 REST, SQL Server, SMTP Connectors (needs #93, #246, #247)~~ | M |
| ~~#91 Asynchronous Endpoints~~ (needs ~~#86~~, ~~#87~~, ~~#244~~) | M | ~~#95 Retries and Incidents~~ | L |
| ~~#90 Step Endpoints~~ | L | ~~#96 Partner Endpoint gateway~~ | M |
|  |  | ~~#233 Lookup Definition and Publish rules~~ | M |
|  |  | ~~#234 Options route, cache and outage behaviour (needs ~~#96~~, ~~#233~~)~~ | M |
|  |  | ~~#235 Lookup renderer and server-side value check (needs ~~#233~~, ~~#234~~)~~ | M |
|  |  | ~~#159 Dependent Lookups (needs ~~#233~~, ~~#234~~, ~~#235~~)~~ | M |
|  |  | ~~#160 Type-ahead Lookups (needs ~~#159~~, ~~#233~~, ~~#234~~, ~~#235~~)~~ | M |
|  |  | ~~#97 API and integration demo~~ (needs ~~#87~~, ~~#90~~, ~~#93~~, ~~#94~~, ~~#95~~, ~~#244~~, ~~#245~~, ~~#402~~) | S |

## Phase 5: Builders and data (A 33 · B 27)

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#98 Managed Table Entities~~ | L | ~~#203 Page schema and Component registry~~ | L |
| #183 References between Entities (needs ~~#98~~, ~~#101~~) | L | ~~#101 Grids~~ | L |
| ~~#99 Migration planner (needs #98)~~ | L | ~~#204 Page editor (Puck) (needs #203)~~ | L |
| ~~#363 Elsa Studio login for every new Application~~ | S | ~~#360 Design system~~ | L |
| ~~#117 Reporting Views (needs #98)~~ | L | ~~#205 Published Pages in the Runtime~~ | L |
| #106 Custom domains | M | ~~#102 Grid grouping and export (needs ~~#101~~)~~ | M |
| ~~#100 Storage Mode switch~~ (needs ~~#98~~, ~~#99~~) | L | ~~#105 Themes and Layout Templates~~ | M |
| ~~#118 Telerik reports (needs #117, #204)~~ | L | ~~#104 Dashboards (needs ~~#101~~, ~~#203~~, ~~#205~~)~~ | M |
| ~~#377 Detail List field type (ADR-0057)~~ | L | ~~#378 Data Grid Form component (needs ~~#377~~)~~ | L |
| #379 Detail Lists on record page, history, Endpoints, OpenAPI (needs ~~#377~~) | M | ~~#382 Outcome Comment on Return/Reject~~ | M |
| ~~#380 Rule aggregates over Detail Rows~~ (needs ~~#377~~) | M |  |  |
| #381 Managed Table storage for Detail Lists (needs ~~#98~~, ~~#377~~) | M |  |  |
| ~~#402 Application API docs page: session access, Personal API Token, Genesis look~~ | M | ~~#400 Step Field Access: Read, Write or Hidden per field at a step~~ | M |
| ~~#401 Report authoring inside Genesis (needs #118, #117)~~ | M |  |  |
|  |  | ~~#107 Builders demo~~ (needs ~~#363~~, ~~#98~~, ~~#101~~, ~~#102~~, ~~#104~~, ~~#105~~, ~~#118~~, ~~#204~~, ~~#205~~) | M |

## Phase 6: Production readiness (A 17 · B 16)

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#222 Keycloak realm per environment~~ | S | #206 Harbor and pinned images | M |
| ~~#224 Package format, export and content hash~~ | M | #207 Observability and alerts (needs #206) | L |
| ~~#225 Import, mapping and full Publish validation~~ (needs ~~#224~~) | L | #208 Storage: SeaweedFS (needs #206) | M |
| #226 Import screen, Studio profile and production guard (needs #225) | M | #187 Performance and load test | M |
| ~~#111 Outage Notice~~ | S | #230 OpenBao HA, unseal custody and snapshots (needs #206) | M |
| #113 Keycloak upgrade routine (needs #222) | M | #231 Load balancers, gateways and Keycloak two of each (needs #206, #222) | L |
| #191 Retention and cleanup jobs | M | #232 Scanner signature mirror and the off-platform audit copy (needs #208) | M |
| ~~#228 pgBackRest, PITR and encrypted backups~~ | L |  |  |
| ~~#227 Patroni failover and host reconnection~~ | L |  |  |
| #229 SeaweedFS, Keycloak and OpenBao backup drills (needs #111, #208, ~~#227~~, ~~#228~~, #230, #231) | M |  |  |
| #188 Archive an Application | M |  |  |

**Both:** #248 install test and production from empty servers, #112 move to GitLab, #114 pen test and runbooks, #115 pilot go-live (the last issue: its body lists the proof for every acceptance criterion AC-01 to AC-20).

## Phase 7: Plugins, post-MVP (A 2 · B 9; ADR-0056)

| Lane A | W | Lane B | W |
|---|---|---|---|
| ~~#162 ADR: Plugins (ADR-0056)~~ | S | ~~#163 Code plugins: registry (needs #162; ADR-0056)~~ | L |
| #165 Content plugins (needs ~~#162~~, ~~#163~~; ADR-0056) | M | ~~#236 Connector plugin kind (needs ~~#163~~)~~; ~~Publish gate split to #468~~ | M |
|  |  | ~~#237 Rule function plugin kind (needs ~~#163~~)~~ | M |
|  |  | ~~#238 Form component plugin kind (needs ~~#163~~)~~ | M |

## Decisions and what still waits for EGX

All software decisions are made; they are in ADR-0053 to ADR-0056 and in the "Amendment (2026-12-11)" sections of the ADRs. Every coding issue is `ready-for-agent` and can be built from its own text. Read `docs/agents/executor-guide.md` once first.

Only EGX can settle these. They block go-live (#115), not coding:

- **Sign-offs:** #32 pilot scope, #33 internet exposure, #34 Outage Notice, #35 audit retention, #37 Keycloak, #194 personal data.
- **Names:** penetration-test vendor (#114), GitLab runners (#112), OpenBao key holders (#230), pilot Partners (#115), owner of custom-domain certificates (#106), Telerik renewal date (#118).

## Skills

Every coding issue names its Matt skills and its ECC skills. `docs/agents/executor-guide.md` says how an agent without ECC reads them as files.

| Work | Matt | ECC: read before coding | ECC: review |
|---|---|---|---|
| .NET | `implement`, `tdd`, `code-review` | `dotnet-patterns`, `csharp-testing` | `csharp-reviewer` |
| Database | `implement`, `tdd`, `code-review` | `postgres-patterns`, `database-migrations` | `database-reviewer` |
| Screens | `implement`, `tdd`, `code-review` | `react-patterns`, `react-testing`, `frontend-a11y` | `react-reviewer` |
| Login, permissions, Partners, secrets, uploads, outbound calls | `implement`, `tdd`, `code-review` | `security-review` | `security-reviewer` |
| Infrastructure | `implement`, `code-review` | `docker-patterns`, `deployment-patterns` | `security-reviewer` |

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
| P8 #49 Dynamic API | [dynamic-api-dispatcher](../research/dynamic-api-dispatcher.md) | `DynamicApi*.cs` | **#86**, #87, #96, #244, #245 |
| P9 #50 UI libraries | [ui-rtl-phase0](../research/ui-rtl-phase0.md) (report viewer moves to #118; EGX owns the Telerik licence, ADR-0051) | `UiRtl/`, `Excel/`, `web/src/ui-rtl/` | **#101**, #102, #104, #118, #203–#205 |
| P10 #51 Attachments | [attachment-scanning](../research/attachment-scanning.md) | `Attachments/` | **#79** |
| #53 Thin Disclosure slice | [disclosure-slice](../research/disclosure-slice.md) | `Disclosure/` | **#75**, #87, #178 |
| #52 Licences | [dependency-licence-audit](../research/dependency-licence-audit.md), [register](../dependency-register.md) | — | every issue that adds a dependency |


## People tasks (chase, not code)

- Lane A owner: sign-offs #32, #33, #34, #35, #37, #194.
- Lane B owner: the names listed above.

**Open weight (MVP, Phases 2–6, one lane only):** Lane A 19 · Lane B 19 (unstruck rows of Phases 2–6, as of 2026-12-23). Shared issues are extra.
