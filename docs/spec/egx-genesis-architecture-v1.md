# EGX Genesis: Architecture and Delivery Plan v1.0

**Status:** Accepted architecture, from the wayfinder map (GitHub issue #1) and the architecture grilling. Several items still need stakeholder sign-off (§11).
**Replaces:** `enterprise-low-code-platform-specification-v0.3.md` as the source of truth. The v0.3 spec stays as background; where they differ, this document and the ADRs win.
**Decisions:** 51 accepted ADRs in `docs/adr/`. This document summarises them and never overrides them.
**Vocabulary:** `GLOSSARY.md`.

---

## 1. Product

EGX Genesis is a self-hosted, full-stack low-code platform for the Egyptian Exchange. EGX developers (**Creators**) build independent **Applications** (Workflows, Forms, Data Models, Grids, Pages, Dashboards and Endpoints) and publish them as versioned **Releases**, with no software deployment per change. EGX staff (**Business Users**) and outside organisations (**Partners**, such as Listed Companies) use them.

EGX builds rather than buys (ADR-0011). Creators are developers, not business analysts (ADR-0026).

### 1.1 Hard constraints

- Two developers. The owner keeps the full agreed scope and manages timing.
- On-prem Linux containers; plain Docker for now (ADR-0044).
- PostgreSQL is the platform database.
- Free and open source only: no licence fees, keys or revenue caps (ADR-0050). Exception: Telerik Reporting, which EGX already owns (ADR-0051). AGPL tools only unmodified, with legal sign-off (ADR-0046).
- Production has no outbound internet dependency (ADR-0010). Two inbound paths exist:
  - Partner Endpoints over EGX leased lines and VPNs (ADR-0019).
  - External Applications' Runtime over the internet, through a hardened gateway (ADR-0027).
- Arabic and English, RTL and LTR, WCAG 2.2 AA.

### 1.2 Platform invariants

These are restated from `AGENTS.md`. Breaking one requires a new ADR.

- **The backend is authoritative.** Hiding something in the UI never counts as authorization or validation.
- **Deny by default** at every API, record and field.
- **Application scope everywhere.** RLS plus per-Application schemas (ADR-0005). Applications interact only through Endpoints (ADR-0012).
- **No arbitrary code outside Workflows.** Elsa expressions are trusted developer code (ADR-0026).
- **Releases are immutable, and Workflow Instances are fully pinned** (ADR-0006).
- **Elsa alone advances Workflows.** EGX Genesis owns Human Tasks (ADR-0002, ADR-0013).
- **`Records` is the only path to Business Records** (ADR-0001, ADR-0047).
- **Idempotent, durable side effects.** No automatic retry of non-idempotent writes (ADR-0040).
- **Secrets by reference only.** Every privileged action is audited in a tamper-evident log (ADR-0023).

---

## 2. Architecture overview

### 2.1 Backend modules (ADR-0001)

One modular .NET 10 backend plus a worker process. Each module owns its PostgreSQL schema and is reached only through its interface.

| Module | Owns |
|---|---|
| **Applications** | Drafts, Versions, Release manifests, Publish, Rollback, Application Packages, domains, Themes, Outage Notices |
| **Access** | Keycloak claims, Membership, Application Roles, Creator/Reviewer/Admin, Partners and Partner Administrators, Partner scoping, field permissions, Personal API Tokens |
| **Records** | Data Models, both Storage Modes, validation, migrations, Retired Fields, Grid queries and exports, Reporting Views, Attachments and scanning |
| **Workflows** | Elsa integration, Human Tasks, Task Queues, Assignment, Delegation, Task Inbox, Due Times and Escalation, Distinct-Actor Rule, Submission Points and Receipts |
| **Rules** | The .NET Rule evaluator and the conformance suite |
| **Integrations** | Data Sources, Data Operations, Connectors, Secret References, egress allowlist, retries and Incidents |
| **Endpoints** | Dispatcher, route registry, Step Endpoints, Executions, OpenAPI, idempotency, rate limits |
| **Audit & Outbox** | Hash-chained audit, external copy, outbox delivery, notifications |

### 2.2 Runtime topology

```mermaid
flowchart LR
    INET[Partner Users - internet] --> WAF[NGINX + ModSecurity gateway]
    PL[Partner systems - leased line / VPN] --> EGW[Endpoint gateway]
    STAFF[EGX staff] --> LB[Internal load balancer]
    WAF --> H1 & H2
    EGW --> H1 & H2
    LB --> H1 & H2
    subgraph H1[App host 1 - Docker Compose]
      API1[.NET API + BFF] ; W1[Worker + Elsa]
    end
    subgraph H2[App host 2 - Docker Compose]
      API2[.NET API + BFF] ; W2[Worker + Elsa]
    end
    H1 & H2 --> PG[(PostgreSQL - Patroni primary/standby)]
    H1 & H2 --> S3[(SeaweedFS object storage)]
    H1 & H2 --> KC[Keycloak <- AD]
    H1 & H2 --> BAO[OpenBao secrets]
    H1 & H2 --> AV[ClamAV / EGX ICAP]
    H1 & H2 --> MAIL[EGX mail relay]
    H1 & H2 --> OBS[OTel -> Prometheus / Loki / Tempo / Grafana]
    PG --> SIEM[Audit copy - EGX SIEM / write-once]
```

### 2.3 Environments (ADR-0035, ADR-0039)

- **dev and test:** include the Studio and Elsa Studio, and use test Data Sources.
- **production:** Runtime plus an import-and-publish screen only. There is no design tooling in production.
- **Promotion:** Releases move between environments as credential-free **Application Packages**.
- **Source and CI:**
  - During development, the code and CI live on GitHub.
  - The project moves to EGX GitLab before production. Production images are built only by GitLab CI on EGX runners, then signed, given an SBOM and scanned.

### 2.4 Technology stack

| Layer | Choice | ADR |
|---|---|---|
| Backend | .NET 10, modular monolith + worker | 0001 |
| Workflow | Elsa 3 (engine); Elsa Studio as the Creators' designer, drafts only | 0002, 0026 |
| Frontend | React + TypeScript, Vite SPA, .NET BFF; Runtime and Studio bundles | 0025 |
| Forms | Form.io OSS builder and renderer, Bootstrap 5 variables themed from tokens | 0003, 0017, 0021 |
| UI | shadcn/ui, TanStack Table, Puck (behind our own Page schema), ECharts | 0043 |
| Reports | Telerik Reporting (EGX-owned licence) on Reporting Views | 0051 |
| Rules | Custom typed JSON Rules, TS + .NET evaluators | 0007 |
| Database | PostgreSQL, RLS, per-Application schemas, Patroni + pgBackRest | 0004, 0005, 0044 |
| Identity | Keycloak + AD federation, MFA for Partner Users | 0014, 0016, 0027 |
| Infrastructure | Plain Docker; SeaweedFS, OpenBao, NGINX + ModSecurity + CRS v4, Harbor, cosign/Syft/Grype, OTel + Grafana stack | 0044, 0046 |

---

## 3. Capability catalogue

Every capability is **MVP** unless marked **Future**.

### 3.1 Multi-application architecture and isolation

- Applications with Membership and Application Roles; per-Application subdomain plus optional custom domain (ADR-0020).
- Isolation through `application_id` + RLS on all shared tables and Managed Tables; Managed Tables in per-Application schemas; transactional `SET LOCAL`; deny-when-missing; FORCE RLS (ADR-0005).
- Cross-Application interaction only through Endpoints and Service Identities (ADR-0012, ADR-0032).
- External Applications whose Runtime is internet-facing, with MFA (ADR-0027).
- **Future:** explicit cross-Application grants and Content Plugins; database-per-organisation isolation.

### 3.2 Workflows (Elsa)

- Elsa executes; Creators design in Elsa Studio (drafts only); EGX Genesis publishes through Releases (ADR-0002, ADR-0026).
- Platform-owned Human Tasks.
  - **Completion transaction:** the Human Task completion and resume request commit together in the platform outbox transaction. Elsa resumes from the bookmark in the worker after commit, as verified by P1 (ADR-0013).
  - **Task model:** Task Queues, Return, Outcome Comments required per outcome, the Distinct-Actor Rule (ADR-0049), optional Due Time / Reminders / Escalation (ADR-0034), and limited Delegation (ADR-0048).
- Custom Elsa Activities: **Run Data Operation**, **Evaluate Rule**.
- Routing uses Elsa expressions; values shared by Forms and Workflows are Rules (ADR-0007).
- Retry by operation type; Incidents with Retry / Cancel / Resolve manually (ADR-0040).
- **Future:** Polls and committee voting, parallel fork/join, sub-workflows, event/webhook waits, migration of running instances and compatible patches.

### 3.3 Forms (Form.io)

- Visual drag-and-drop building per step; validations set in the builder are translated to server-side validators; Forms may only be stricter than the Data Model (ADR-0017).
- Custom JS is blocked in three layers: `noeval`, builder overrides and a Publish allowlist.
- All assets are bundled locally, no CDN (ADR-0010); Bootstrap RTL; theme tokens map to Bootstrap variables (ADR-0003, ADR-0021).
- Data Grid component for master-detail lines, bound to a Detail List field (ADR-0057).
- Localised Text component (ADR-0038); our own Attachment component (Form.io's premium File component is not used) through the scan pipeline (ADR-0028, ADR-0050).
- Submission points create immutable Form Submissions with Submission Receipts (ADR-0029).
- **Future:** a shadcn-based Form.io template pack.

### 3.4 Dynamic REST API

- Catch-all metadata dispatcher; OpenAPI 3.1 generated per Release; locally bundled Swagger UI (ADR-0008).
- Step Endpoints for every Workflow start and step action (ADR-0030). Endpoints dispatch only to Workflows or `Records`, never to a Data Operation directly.
- Asynchronous Endpoints return `202` with an Execution id and a status URL (ADR-0008).
- Callers authenticate in one of two ways:
  - **People** use Personal API Tokens. They are created after an MFA login, stored hashed, and checked against a user-status cache fed by Keycloak events, with a 5-minute fallback (ADR-0031).
  - **Internal systems** use Service Identities (ADR-0032).
- Idempotency stored in PostgreSQL: 422 for key reuse with a different payload, 409 for state conflicts. Errors are RFC 9457 Problem Details.
- Platform-enforced Partner scoping, with 404 for records the caller doesn't own (ADR-0022). Approximate per-node rate limits (ADR-0042).
- **Future:** callbacks, inbound webhooks, queue triggers, OAuth authorization-code callers.

### 3.5 Data Models and migrations

- Logical Data Models with two Storage Modes per Entity: **Record Store** and **Managed Table**. A one-way online switch from Record Store to Managed Table (ADR-0009).
- Additive-only changes, using a Publish-time allowlist of online-safe changes. Anything else is done as add, copy, then retire.
- Every migration step has a lock timeout; constraints are added `NOT VALID` and validated afterwards; indexes are built concurrently (ADR-0018).
- Our own small migration planner; a restricted migration role owns the tables.
- Localised Text field type (ADR-0038); Partner Owner field (ADR-0022).
- Detail List field type for master-detail lines, stored inside the header record; a child table in Managed Table mode (ADR-0057). Reference fields (many-to-one) link independent records (ADR-0009).
- **Future:** a reverse Storage Mode switch (if ever needed); reporting projections.

### 3.6 Pages, dashboards and grids

- Grids are Definitions on TanStack Table. Grouping, aggregates and export run on the server through `Records` (ADR-0036, ADR-0043).
- The Page and Dashboard builder (Puck, behind our own Page schema), with KPI cards, ECharts charts, breakpoint previews and accessibility checks.
- Themes (tokens) and Layout Templates; custom CSS is never allowed (ADR-0021).
- Reports: Telerik Reporting on permission-filtered, read-only Reporting Views, never on raw tables; designed in the Studio, viewed in the Runtime (ADR-0051).

### 3.7 Authentication, authorization and auditing

- Keycloak with AD federation; people facts (manager, department) are resolved when a task is created (ADR-0014, ADR-0016).
- **Design-time roles:** Creator / Reviewer per Application; Admin platform-wide; no four-eyes rule.
- **Admin data access:** the Admin sees Business Records only through a self-granted, audited Application Role (ADR-0015).
- Partner Administrators with a 90-day access review (ADR-0041).
- Our own authorization layer in `Access`: action, Entity and field permissions per Application Role, enforced by `Records` on every path (ADR-0047).
- Tamper-evident audit: insert-only, hash-chained, with a continuous external copy (ADR-0023).
- Quarterly Keycloak upgrade routine (ADR-0014).

### 3.8 Business rules and validation

- **Constraint layers:**
  - Data Model constraints apply on every path.
  - Form step constraints apply on that step only, and only stricter.
- **Rules** cover Form behaviour and record validation. They use a custom typed JSON format with TS + .NET evaluators and a shared conformance suite, and Publish blocks on any disagreement between the two.
- **Form.io adapter:** a small adapter applies Rule results to Forms, and the server re-evaluates visibility (ADR-0007).

### 3.9 Publishing, versioning and rollback

- Immutable Versions and Releases; full pinning of Workflow Instances; Rollback affects only new work (ADR-0006).
- Reviewer (or Admin) publishes; Admin bulk actions handle running instances on a defective Release.
- Packages are promoted between environments, with Data Source mapping per environment (ADR-0035).
- On Publish, every host is refreshed and must confirm; each host also polls every 30 seconds (ADR-0045).

### 3.10 Scalability, reliability and deployment

- **Availability:** single-site HA on 2+ identical Docker hosts behind health-checked load balancing; Patroni failover; RPO 15 min, RTO 4 h, 99.9% (ADR-0033, ADR-0044).
- **Outage Notice** procedure for deadline extensions (ADR-0033).
- **Notifications:** in-app, plus email through the EGX mail relay. Emails carry links only, never business content (ADR-0037).
- **Infrastructure baseline and exceptions** (ADR-0046).
- **Future:** Docker Swarm or k3s; a second data centre; SMS; Valkey cache.

---

## 4. Pilot: the Disclosure system (provisional, needs stakeholder sign-off)

Listed Companies submit Disclosures to EGX.

```mermaid
flowchart LR
    P[Preparer<br/>Partner User] --> CA[Company Approver<br/>Partner User]
    CA -->|send = Submission Receipt| L1[EGX Examiner L1<br/>Task Queue]
    L1 --> L2[EGX Examiner L2<br/>Task Queue]
    L1 -->|Return| P
    L2 -->|Return| P
    L2 -->|Accept / Reject| END([Done])
```

- **Channels:** UI over the internet as an External Application, or the API through Step Endpoints. Both run the same checks.
- **Examiners:** L1 and L2 must be different people. L2 decides Accept or Reject.
- **Content:** Localised Text and scanned Attachments. The company's send creates an immutable numbered Submission and a Submission Receipt.
- **Optional:** Due Times, Reminders and Escalation; Delegation within the same role.

---

## 5. MVP acceptance criteria

| ID | Criterion | ADRs |
|---|---|---|
| AC-01 | Two Applications on their own subdomains are isolated; cross-Application reads and writes, including Managed Tables and wrong-schema queries, return nothing. | 0005, 0020 |
| AC-02 | A Creator builds the Disclosure Workflow in Elsa Studio and its Forms in Form.io; the Workflow can't go live from Studio, only through a Reviewer Publish. | 0015, 0026 |
| AC-03 | A Workflow suspends at a Human Task, survives a restart of every host, and resumes after authorized completion; completion and resume never diverge silently. | 0013 |
| AC-04 | Form step validations and Data Model constraints are enforced on the server, including when the request bypasses the UI or comes through a Step Endpoint. | 0017, 0030 |
| AC-05 | Return, Accept and Reject work with full history; Examiner L1 and L2 must be different people on every path. | 0013, 0049 |
| AC-06 | A Partner User sees and acts only on their own Partner's records, via UI, Grid, export or Endpoint; others' records return 404. | 0022, 0047 |
| AC-07 | Field permissions hide `examinerNotes` from Partner Users on every path. | 0047 |
| AC-08 | Publishing a new Release doesn't change running instances; Rollback works after a Data Model change. | 0006, 0018 |
| AC-09 | A duplicate Step Endpoint call with the same Idempotency-Key acts once; a different payload returns 422. | 0008 |
| AC-10 | Disabling a person in Keycloak stops their Personal API Token within 5 minutes. | 0031 |
| AC-11 | A Company Approver's send produces an immutable Submission and a Submission Receipt with server UTC time and hashes. | 0029 |
| AC-12 | An uploaded file can't be opened until it passes type check and scan. | 0028 |
| AC-13 | A Data Operation against Oracle runs from a Workflow; a failed non-idempotent write creates an Incident; Retry, Cancel and Resolve manually are audited. | 0024, 0040 |
| AC-14 | A Grid and a Dashboard page are built and published without a software release, in Arabic RTL and English. | 0036, 0043 |
| AC-15 | An Application Package moves dev → test → prod; production has no Studio or Elsa Studio. | 0035 |
| AC-16 | Killing one app host doesn't interrupt users; a PostgreSQL primary failure recovers automatically. | 0033, 0044 |
| AC-17 | The audit hash chain verifies; deleting an audit row is detected. | 0023 |
| AC-18 | All runtime and Studio assets load with the internet blocked. | 0010 |
| AC-19 | The External Runtime passes a penetration test; Partner Users must use MFA. | 0027 |
| AC-20 | A Telerik report built on Reporting Views shows only fields the viewer's role may read and, for Partner Users, only their own Partner's rows; it works in Arabic RTL. | 0051 |

---

## 6. Delivery roadmap: phases 0–6

Each phase builds on the previous one. The Disclosure pilot goes live at the end of Phase 6. Phases 2–3 provide a working system for internal testing only. The owner manages timing, so no durations are given.

### Phase 0: Technical validation

- **Goal:** prove the riskiest assumptions before building on them.
- **Work:** tests P1–P10 (§7), plus a thin Disclosure slice from Preparer to Examiner L2. The slice runs through both a Form and a Step Endpoint, on two hosts, with the internet blocked. Also verify and pin the licence and version of every dependency named in the ADRs, including the unverified ones in ADR-0046 and a .NET Excel writer (ADR-0043).
- **Exit:** every gate passes, or the affected ADR is reopened as §7 specifies.

### Phase 1: Foundation

- **Goal:** a secure, empty platform with two isolated Applications.
- **Work:**
  1. Solution skeleton with the eight modules, schemas per module, architecture tests enforcing module seams and the `Records`-only rule (ADR-0001).
  2. PostgreSQL with the migration role vs runtime role, RLS policies, transactional `SET LOCAL` wrapper, FORCE RLS, isolation negative-test suite (ADR-0005).
  3. Keycloak + AD federation, .NET BFF login with host-only cookies and CSRF protection, subdomain routing (ADR-0014, 0016, 0020, 0025).
  4. `Access`: Membership, Application Roles, Creator/Reviewer/Admin, deny-by-default action/Entity/field permission evaluation (ADR-0015, 0047).
  5. `Applications`: Drafts, Versions, Release manifest, Publish/Rollback skeleton, host refresh (ADR-0006, 0045).
  6. Audit & Outbox: insert-only hash-chained audit, verification job, external copy (ADR-0023).
  7. Plain Docker Compose stack, two hosts behind a load balancer, GitHub CI with portable build scripts (ADR-0039, 0044).
- **Depends on:** Phase 0 gate P6.
- **Exit:**
  - Two Applications exist on their own subdomains, with SSO.
  - Isolation negative tests pass.
  - Audit verifies.
  - A Release can be published and rolled back.
  - Covers AC-01 for shared tables and AC-17.

### Phase 2: Core workflow

- **Goal:** EGX staff run the full Disclosure flow internally.
- **Work:**
  1. Elsa integration on two hosts: distributed lock, clustered timers, definition refresh (ADR-0002, 0044, 0045).
  2. Elsa Studio in dev/test behind Keycloak, drafts only; draft export into Releases (ADR-0026).
  3. Human Tasks: completion transaction with an outbox, Task Queues, claim, Return, Distinct-Actor Rule (ADR-0049), Task Inbox; resolve people facts at creation (ADR-0013, 0016).
  4. `Records` with Record Store Entities, Data Model Versions, Data Model constraints (ADR-0009, 0017).
  5. Form.io builder and renderer: offline mirror, `noeval`, builder overrides, Publish allowlist, server validators with parity corpus (ADR-0003, 0017).
  6. Rules: JSON format, TS + .NET evaluators, conformance suite, Form.io adapter, Evaluate Rule Activity (ADR-0007).
  7. Full pinning of Workflow Instances; Admin bulk actions for running instances (ADR-0006).
- **Depends on:** Phase 1; Phase 0 gates P1–P5.
- **Exit:** the internal Disclosure flow works end to end with Return and different-people Examiners (AC-02, AC-03, AC-04 UI path, AC-05, AC-08 partial).

### Phase 3: Partner-facing

- **Goal:** Listed Companies use the system securely from the internet.
- **Work:**
  1. External Application Runtime behind NGINX + ModSecurity + CRS v4; Keycloak MFA for Partner Users (ADR-0027, 0046).
  2. Partners, Partner Owner field, platform-enforced scoping with 404 (ADR-0022).
  3. Partner Administrators and the 90-day access review (ADR-0041).
  4. Attachments: type check, quarantine, ClamAV/ICAP scan, SeaweedFS storage, authorized download (ADR-0028).
  5. Submission points, immutable Submissions, Submission Receipts (ADR-0029).
  6. Localised Text field and Form.io component, Arabic-aware search (ADR-0038).
  7. Notifications: in-app plus email through the relay, links only, outbox (ADR-0037).
  8. Optional Due Times, Reminders and Escalation; Delegation (ADR-0034, 0048).
- **Depends on:** Phase 2; Phase 0 gate P10.
- **Exit:** a company submits a Disclosure from the internet and receives a Receipt (AC-06 UI path, AC-07, AC-11, AC-12).

### Phase 4: Integration and API

- **Goal:** systems talk to EGX Genesis, and Workflows talk to systems.
- **Work:**
  1. Data Sources (Admin) and Data Operations (Creator): parameterized SQL, API allowlists, typed I/O, timeouts, row limits, Test against non-production (ADR-0024).
  2. Connectors: REST, Oracle, SQL Server, PostgreSQL, SMTP.
  3. Run Data Operation Activity; retries by operation type; Incidents with Retry / Cancel / Resolve manually (ADR-0040).
  4. Dynamic API dispatcher, route registry, OpenAPI 3.1 per Release, Swagger UI, idempotency, asynchronous Endpoints with Executions, Problem Details (ADR-0008).
  5. Step Endpoints for starts and step actions (ADR-0030).
  6. Personal API Tokens with the user-status cache and Keycloak event listener; Service Identities (ADR-0031, 0032).
  7. Partner Endpoint gateway over private links; approximate per-node rate limits (ADR-0019, 0042).
- **Depends on:** Phase 3; Phase 0 gate P8.
- **Exit:** a company submits through the API; a Workflow queries Oracle (AC-04 API path, AC-06 API path, AC-09, AC-10, AC-13).

### Phase 5: Builders and data

- **Goal:** Creators build complete Applications without a software release.
- **Work:**
  1. Managed Tables in per-Application schemas with RLS; migration planner with the safe-change allowlist, lock timeouts and Retired Fields (ADR-0005, 0009, 0018).
  2. Online one-way Storage Mode switch from Record Store to Managed Table (ADR-0009).
  3. Grids on TanStack Table with server-side grouping, aggregates and export (ADR-0036, 0043).
  4. Page and Dashboard builder: Puck behind our own Page schema, ECharts, KPI cards, breakpoints, accessibility checks (ADR-0036, 0043).
  5. Themes, Layout Templates, Form theming through Bootstrap variables; custom domains (ADR-0020, 0021).
  6. Reporting Views and Telerik Reporting: report designer in the Studio, report viewer Component in the Runtime (ADR-0051).
  7. Master-detail: Detail List fields, the Data Grid Form component, row aggregates in Rules, Detail Lists on the record page, Endpoints and Managed Tables (ADR-0057); Outcome Comments on Human Task steps.
- **Depends on:** Phase 4; Phase 0 gates P7 and P9.
- **Exit:** a new Application with a Grid and a Dashboard is built and published with no software release (AC-01 Managed Tables, AC-14, AC-08 Data Model rollback, AC-20).

### Phase 6: Production readiness and pilot go-live

- **Goal:** the Disclosure pilot is live in production.
- **Work:**
  1. Application Package export and import with Data Source mapping; production without design tools (ADR-0035).
  2. Full HA: Patroni, pgBackRest, off-site backups, failover and restore drills; Outage Notice procedure (ADR-0033, 0044).
  3. Infrastructure baseline: OpenBao, SeaweedFS replication, Harbor, observability stack, alerts on Incidents and backlog (ADR-0046).
  4. Move to EGX GitLab; GitLab CI on EGX runners; signed images, SBOM and vulnerability gates; production accepts only signed images (ADR-0039).
  5. Keycloak upgrade routine and automated login suite (ADR-0014).
  6. Penetration test of the External Runtime and Partner Endpoints; runbooks; stakeholder sign-offs (§11).
  7. Pilot onboarding: Partners, Partner Administrators, Examiner Task Queues.
- **Depends on:** Phases 1–5.
- **Exit:** AC-15, AC-16, AC-18 and AC-19 pass, all MVP acceptance criteria (§5) pass in production, and the pilot is live.

### Phase 7: Plugins

- **Goal:** EGX Genesis is extended without runtime code upload: content plugins add Definitions, and code plugins ship in the platform image through CI and are enabled per Application.
- **Work:**
  1. Content plugins: install an Application template as Definitions through the Application Package import (#108, #165).
  2. Code plugins: manifest, registry and per-Application enablement (#163); Activity, Connector, trusted Rule function and Form component contributions (#164).
- **Depends on:** Phase 6.
- **Exit:** one content plugin and one code plugin are installed, enabled and disabled in a test Application; the code plugin passes the ADR-0050 licence check and the audit shows the enable and disable.

### After Phase 7: Future capabilities

These are prioritised from pilot feedback (§9) and become new phases.

---

## 7. Phase 0 test plan

| # | Test | Proves | If it fails |
|---|---|---|---|
| P1 | Elsa shared transaction (TransactionScope with sequential connections); does DispatchResume run following steps synchronously? | ADR-0013 | Use the outbox fallback in ADR-0013 |
| P2 | Elsa Studio is draft-only behind Keycloak OIDC with permission mapping; Draft export and import into our Release | ADR-0026, 0035 | Reopen ADR-0026 |
| P3 | Elsa on 2 hosts: distributed lock, clustered Quartz, refresh hook, pause and resume across a restart | ADR-0033, 0044, 0045 | Reconsider a broker or Swarm |
| P4 | Form.io with internet blocked, Arabic RTL, Bootstrap theme variables, `noeval` + builder overrides, custom component pattern, .NET validator parity | ADR-0003, 0017, 0021 | Reopen ADR-0003 if offline or RTL fails |
| P5 | TS and .NET Rule evaluator parity on decimals, dates and nulls | ADR-0007 | Fix the evaluators |
| P6 | RLS isolation: transactional wrapper, FORCE RLS, cross-Application negative tests including Managed Tables | ADR-0005 | **Blocker** |
| P7 | Migration planner on a 1-million-row Managed Table; online Record Store → Managed Table switch; lock timeouts | ADR-0009, 0018 | Narrow the allowlist |
| P8 | Dynamic API: publish without restart on 2 hosts, OpenAPI, 422 idempotency, token revocation within 5 minutes, per-node rate limits | ADR-0008, 0031, 0042, 0045 | Fix the design; revocation is a blocker |
| P9 | Puck, TanStack Table, ECharts and the Telerik report viewer in Arabic RTL and offline; server-side Excel export | ADR-0043 | Swap the failing library. Partial: viewer blocked on EGX’s Telerik mirror and licence |
| P10 | Attachments: real-type check, quarantine, scan (ClamAV or EGX ICAP) | ADR-0028 | **Blocker** for External Applications |

### Phase 0 results

- **P1 — PASS with outbox fallback** (issue #43). The worker resumes the Workflow after the Human Task completion commits. [ADR-0013](../adr/0013-platform-owns-human-tasks.md#phase-0-p1-result)
- **P2 — PASS** (issue #44). A Creator saved an Activity-bearing Draft in Elsa Studio behind Keycloak. The Release Service Identity promoted the Draft with its source Workflow Version preserved in the Release manifest. [ADR-0026](../adr/0026-developers-build-workflows-in-elsa-studio.md#phase-0-p2-result)
- **P3 — PASS** (issue #45). Two independent Elsa worker processes on one PostgreSQL database: both honored the PostgreSQL advisory lock and competing bookmark resumes executed one Activity. Quartz fired the timer once with both workers active and once in a separate scenario after the scheduling worker was killed. The refresh hook switched new Workflow Instances to the new published Version on both workers, and a paused Workflow Instance resumed after both processes restarted. [ADR-0033](../adr/0033-single-site-high-availability.md#phase-0-p3-result)
- **P9 — PASS for the UI libraries and Excel; the report viewer remains BLOCKED on EGX’s Telerik mirror and licence** (issue #50). TanStack Table 9.3.1, ECharts 6.1.0 and Puck (`@puckeditor/core` 0.24.2) render, sort, drag and edit in Arabic RTL with zero non-localhost requests; ClosedXML 0.105.1 writes server-side RTL .xlsx exports with Arabic content. The Telerik viewer still requires an offline Arabic RTL run against a licensed Reporting REST service using packages from EGX’s internal mirror (ADR-0051). Licence coverage is tracked in issue #116 and the reporting viewer in issue #118. [UI RTL Phase 0 results](../research/ui-rtl-phase0.md)
- **P4 — PASS** (issue #46). The supported Form.io palette works offline. The browser proof checks an RTL-specific Bootstrap layout, Theme isolation, builder restrictions and a custom Attachment. A shared corpus checks the supported Form validations in Chromium and .NET. [Form.io Phase 0 results](../research/formio-phase0.md)
- **P5 — PASS** (issue #47). [Rule evaluator parity results](../research/rule-evaluator-parity.md)
- **P6 — PASS** (issue #42). [RLS isolation results](../research/rls-isolation.md)
- **P7 — PASS** (issue #48). Allowlisted changes never block users on a 1-million-row Managed Table; the Record Store → Managed Table switch runs online with pinned readers intact. [Migration planner results](../research/migration-planner.md)
- **P8 — PASS** (issue #49). A publish serves a new route on two hosts without restart via the ADR-0045 refresh; OpenAPI 3.1 documents are generated at Publish and served with a bundled (offline) Swagger UI; idempotency returns 422 on key reuse with a different payload and replays the stored response otherwise; a disabled user's token is rejected within the cache-TTL bound (≤ 5 minutes); per-node rate limits reject with 429 + Retry-After without affecting the other node. [Dynamic API dispatcher results](../research/dynamic-api-dispatcher.md)
- **P10 — PASS** (issues #51 and #136). Content checks reject a renamed PE executable and distinguish DOCX and XLSX from other packages. Uploads land in quarantine and downloads return 403 until ClamAV returns a clean verdict. The spike isolates EICAR in a PDF content stream and keeps the Attachment unopenable after a scanner connection failure. [ADR-0028](../adr/0028-scanned-quarantined-attachments.md#phase-0-p10-result) · [Attachment scanning results](../research/attachment-scanning.md)
- **Licence and version pinning — DONE** (issue #52). Every dependency named in the ADRs is verified against ADR-0050 and pinned in the [dependency register](../dependency-register.md); compose images are pinned by digest; Shouldly 4.3.0 chosen for test assertions; no new licence conflicts (AGPL observability sign-off remains issue #36). [Dependency licence audit](../research/dependency-licence-audit.md)
- **Thin Disclosure slice — PASS** (issue #53). Preparer → Company Approver → Examiner L1 → L2 completes through Forms and through Step Endpoints, on two hosts with outbound internet blocked (proxy-level canary proof). Step Endpoints are idempotent (byte-identical replay, 422 on key reuse with a different payload) and deny by default (401/403/409 negative tests); a host killed mid-flow is replaced by the survivor. [Disclosure slice results](../research/disclosure-slice.md)


### Phase 0 gate (issue #54)

**PASSED — 2026-12-08.** All ten tests and the thin Disclosure slice pass; no ADR is reopened.

- **P1** passed through its planned fallback: the platform outbox (ADR-0013) is the adopted design, not a failure.
- **P9** is partial by design: the Telerik report viewer stays blocked on EGX's licence and internal mirror (#116, #118). It blocks only #118 in Phase 5; the UI libraries and Excel export pass.
- Every remaining gap is carried as a checklist item into the later issue that owns it (see `docs/plan/parallel-lanes.md`, "Spike references").
- Phases may start as their dependencies in §6 allow: Phase 1 needs only P6.

---

## 8. Key risks

| Risk | Mitigation |
|---|---|
| Elsa is effectively maintained by one person; package and permission churn between versions | Small seam (start / resume / cancel); pin versions; Phase 0 P1–P3 |
| Scope is large for two developers | Owner-managed timing; phases deliver testable increments |
| Form.io and our design system diverge | Bootstrap-variable theming; template pack possible later |
| Internet-facing Runtime in a regulated exchange | WAF, MFA, Partner scoping, pentest, stakeholder sign-off |
| Supply-chain compromise (Trivy incident, March 2026) | Internal mirrors, digest pinning, signed images, SBOM |
| Puck is pre-1.0 | Our own Page schema in front of it |
| AGPL observability stack | Unmodified internal use; legal sign-off |

---

## 9. Future capabilities (not in the MVP)

- Polls and committee voting
- Parallel fork/join, sub-workflows, event and webhook waits
- Explicit migration of running Workflow Instances and compatible patches
- Content Plugins; isolation for separate organisations
- Endpoint callbacks, inbound webhooks, queue triggers, OAuth authorization-code callers
- Connectors: SOAP, Kafka and message queues, Oracle stored procedures; SMS
- Reverse Storage Mode switch; BI analytics beyond Telerik reports
- A shadcn-based Form.io template pack
- Docker Swarm or k3s; a second data centre; Valkey cache

---

## 10. Out of scope

- Public SaaS
- Native mobile apps
- Source-code generation or a general-purpose IDE
- Designer code outside Workflows
- Unrestricted production SQL
- Parity with Power Apps or OutSystems

---

## 11. Open items

**Stakeholder sign-off:**
- The Disclosure pilot
- Internet exposure of External Applications (ADR-0027)
- The Outage Notice rule (ADR-0033)
- Audit retention (ADR-0023)
- AGPL observability (ADR-0046)
- Keycloak as the identity provider (ADR-0014)

**Facts to confirm:**
- Does the pilot need SOAP or message queues?
- Is there a regulatory deadline rule for Disclosures?
- Does EGX have an ICAP antivirus gateway?
- Does EGX's Telerik licence cover both developers and embedding the web report designer (ADR-0051)?

---

## 12. ADR index

| ADR | Decision |
|---|---|
| 0001 | Modular .NET backend + worker; eight modules; `Records` is the only path to Business Records |
| 0002 | Elsa is the workflow engine |
| 0003 | Form.io frontend packages, no Form.io server |
| 0004 | PostgreSQL, relational columns + JSONB |
| 0005 | `application_id` + RLS; Managed Tables in per-Application schemas |
| 0006 | Immutable Releases, fully pinned instances |
| 0007 | One typed Rule format, TS + .NET evaluators |
| 0008 | Dynamic API metadata dispatcher |
| 0009 | Two Storage Modes, one-way switch |
| 0010 | Self-hosted, no outbound internet dependency |
| 0011 | Build, not buy |
| 0012 | Applications interact only through Endpoints |
| 0013 | Platform owns Human Tasks and resumes Workflows through an outbox |
| 0014 | Keycloak; quarterly patching |
| 0015 | Creator / Reviewer / Admin; no four-eyes rule |
| 0016 | People facts from AD; Application Roles per Application |
| 0017 | Form step validations server-enforced, stricter only |
| 0018 | Additive Data Model changes; safe-change allowlist |
| 0019 | Partner Endpoints over private links |
| 0020 | Per-Application subdomains |
| 0021 | Themes + Layout Templates; Form theming |
| 0022 | Platform-enforced Partner scoping |
| 0023 | Tamper-evident audit |
| 0024 | Creator-defined Data Operations; MVP Connectors |
| 0025 | Vite SPA + .NET BFF |
| 0026 | Elsa Studio for developer Creators, drafts only |
| 0027 | Internet-facing External Application Runtime |
| 0028 | Scanned, quarantined Attachments |
| 0029 | Immutable Submissions with Receipts |
| 0030 | Step Endpoints |
| 0031 | Personal API Tokens |
| 0032 | Internal Service Identities |
| 0033 | Single-site HA + Outage Notice |
| 0034 | Optional Due Times, Reminders, Escalation |
| 0035 | Design outside production; Application Packages |
| 0036 | Grids + Page/Dashboard builder in MVP |
| 0037 | Notifications: relay email + in-app, links only |
| 0038 | Localised Text |
| 0039 | GitHub for development, GitLab for production |
| 0040 | Retries and Incidents |
| 0041 | Partner Administrators + access review |
| 0042 | Approximate per-node rate limits |
| 0043 | TanStack, Puck, ECharts, shadcn/ui |
| 0044 | Plain Docker identical hosts |
| 0045 | Release refresh without a broker |
| 0046 | Infrastructure baseline + exceptions |
| 0047 | Authorization in `Access`, enforced by `Records` |
| 0048 | Limited out-of-office Delegation |
| 0049 | Distinct-Actor Rule per step |
| 0050 | Free and open source only; paid traps replaced |
| 0051 | Reporting Views + Telerik Reporting |
| 0057 | Detail Lists (master-detail) inside the header Business Record |
