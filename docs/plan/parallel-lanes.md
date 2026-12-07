# Two parallel lanes

Two developers work in parallel. GitHub labels `lane:a` and `lane:b` are the source of truth; this page explains the split.

- **Lane A: Data, security and API.** Isolation, `Records`, Access, Endpoints, Managed Tables, reporting.
- **Lane B: Workflow, forms and operations.** Elsa, Human Tasks, Form.io, UI builders, integrations, infrastructure.

Weights: S = 1, M = 2, L = 3, XL = 5 (relative effort, not days). Each phase is balanced, so neither lane waits long at a phase boundary.

## How to work

1. Take the lowest-numbered open issue in your lane whose blockers are all closed.
2. If your next issue is blocked by the other lane, take your next unblocked one, or help the other lane with the blocker.
3. Issues marked **both** are done together.

## Phase 0: Technical validation (A 14 · B 15)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #42 P6 RLS isolation | M | #43 P1 Elsa narrow transaction | L |
| #47 P5 Rule evaluator parity | M | #44 P2 Elsa Studio drafts only | M |
| #48 P7 Migration planner (after #42) | L | #45 P3 Elsa on two hosts (after #43) | L |
| #49 P8 Dynamic API | L | #46 P4 Form.io | L |
| #52 Licence and version pinning | S | #50 P9 UI libraries + Telerik viewer | M |
| #53 Thin Disclosure slice (needs B's #43–#46) | L | #51 P10 Attachments | M |

**Both:** #54 Phase 0 gate review.

## Phase 1: Foundation (A 9 · B 10)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #55 Module skeleton (first; blocks everything) | M | #57 Login on an Application subdomain | L |
| #56 Isolated database access | M | #62 Two-host deployment | M |
| #58 Tamper-evident audit | M | #59 Applications and Membership (needs A's #56, #58) | M |
| #60 Permissions in Access | L | #61 Publish and Rollback | L |

## Phase 2: Core workflow (A 15 · B 15)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #63 Record Store Entities | L | #64 Elsa on two hosts | M |
| #69 Form.io builder and renderer | L | #65 Elsa Studio in dev/test | M |
| #71 Rules | XL | #66 First Human Task (needs A's #63) | L |
| #74 Pinning and Admin bulk actions | M | #67 Task Queues and outcomes | M |
| #75 Internal Disclosure flow | M | #68 Distinct-Actor Rule | M |
| | | #70 Server-side Form validation (needs A's #69) | L |
| | | #72 Evaluate Rule Activity (needs A's #71) | S |

**Both:** #73 decision on cancelling instances (before #74).

## Phase 3: Partner-facing (A 11 · B 11)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #76 External Applications | M | #79 Attachments | L |
| #77 Partners and Partner Owner scoping | L | #80 Submission Points and Receipts | M |
| #78 Partner Administrators | M | #82 Notifications | M |
| #81 Localised Text | M | #83 Due Times, Reminders, Escalation | M |
| #85 Partner Disclosure flow | M | #84 Delegation | M |

## Phase 4: Integration and API (A 15 · B 14)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #86 First published Endpoint | L | #92 Data Sources and Secret References | M |
| #87 Idempotency | M | #93 Data Operations (Oracle, PostgreSQL) | L |
| #88 Personal API Tokens | L | #94 REST, SQL Server, SMTP Connectors | M |
| #89 Service Identities | M | #95 Retries and Incidents | L |
| #90 Step Endpoints | L | #96 Partner Endpoint gateway (needs A's #90) | M |
| #91 Asynchronous Endpoints | M | #97 API and integration demo | M |

## Phase 5: Builders and data (A 17 · B 16)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #98 Managed Table Entities | L | #101 Grids | L |
| #99 Migration planner | L | #102 Grid grouping and export | M |
| #100 Storage Mode switch | L | #103 Page builder | XL |
| #106 Custom domains | M | #104 Dashboards | M |
| #117 Reporting Views | L | #105 Themes and Layout Templates | M |
| #118 Telerik reports (needs B's #103) | L | #107 Builders demo | M |

## Phase 6: Production readiness (A 6 · B 6)

| Lane A | W | Lane B | W |
|---|---|---|---|
| #108 Application Packages | L | #109 PostgreSQL HA and backups | L |
| #111 Outage Notice | S | #110 Infrastructure baseline | L |
| #113 Keycloak upgrade routine | M | | |

**Both:** #112 move to GitLab, #114 pen test and runbooks, #115 pilot go-live.

## People tasks (chase, not code)

- Lane A owner: sign-offs #32–#37, Telerik licence #116.
- Lane B owner: facts #38 (SOAP/queues, before #94), #39 (deadline rule, before #83), #40 (ICAP, before #110).

**Total weight:** Lane A 87 · Lane B 87.
