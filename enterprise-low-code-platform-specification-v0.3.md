# Enterprise Low-Code Application & Workflow Platform

**Document type:** Product requirements and technical architecture specification  
**Version:** 0.3 — proposed design (data-model-first architecture note added)  
**Date:** 6 December 2026  
**Status:** Draft for architectural review  
**Deployment model:** Self-hosted / on-premises  
**Primary stack:** .NET, Elsa Workflows, React / Next.js, Form.io, PostgreSQL

> This specification consolidates the design discussed for a multi-application, configuration-driven platform. Technology selections, licensing, capacity targets and delivery estimates are proposals, not verified production commitments. The platform is a separate project and is not assumed to be tied to any existing business system.

## Table of contents

1. [Executive summary](#1-executive-summary)
2. [Product goals and scope](#2-product-goals-and-scope)
3. [Users and access roles](#3-users-and-access-roles)
4. [System architecture](#4-system-architecture)
5. [Application designer and runtime](#5-application-designer-and-runtime)
6. [Visual workflow designer](#6-visual-workflow-designer)
7. [Dynamic form engine](#7-dynamic-form-engine)
8. [Business rules and expressions](#8-business-rules-and-expressions)
9. [Dynamic data grids](#9-dynamic-data-grids)
10. [Integration and data source engine](#10-integration-and-data-source-engine)
11. [Page and dashboard designer](#11-page-and-dashboard-designer)
12. [Human tasks, voting and notifications](#12-human-tasks-voting-and-notifications)
13. [Security and isolation](#13-security-and-isolation)
14. [Versioning, publishing and deployment lifecycle](#14-versioning-publishing-and-deployment-lifecycle)
15. [Data model and persistence](#15-data-model-and-persistence)
    - [Architecture note — data-model-first persistence](#154-architecture-note--data-model-first-persistence)
16. [API design](#16-api-design)
    - [Dynamic API Engine — runtime-generated business endpoints](#162-dynamic-api-engine--runtime-generated-business-endpoints)
17. [Worked example](#17-worked-example-procurement-application)
18. [Technology choices and licensing](#18-technology-choices-and-licensing)
19. [Operations and deployment](#19-operations-and-deployment)
20. [Non-functional requirements](#20-non-functional-requirements)
21. [Testing and acceptance](#21-testing-and-acceptance)
22. [Implementation roadmap](#22-implementation-roadmap)
23. [Risks and open decisions](#23-risks-and-open-decisions)
24. [Definition of success](#24-definition-of-success)

---

## 1. Executive summary

The Enterprise Low-Code Application & Workflow Platform is an application factory for internal business systems. It allows authorized administrators and business analysts to build multiple independent applications through visual tools, without requiring a developer to implement and deploy new screens and business processes for every requirement.

An application consists of navigation, pages, workflows, forms, business rules, data grids, dashboards, integrations and permissions. Each workflow is defined as a block diagram; individual steps can present dynamically generated forms, execute automated actions, wait for approval or route requests according to business rules. Published applications run inside a shared runtime using versioned definitions. Applications may also publish runtime-generated REST endpoints backed by workflows or approved data operations, independently of forms or alongside them. The platform is therefore a full-stack low-code application and service factory.

The proposed solution combines an established workflow engine (Elsa), an embeddable form builder and renderer (Form.io), and a custom application management layer. The platform owns security, publishing, data access, user experience and cross-module orchestration. It does not rely on a hosted Form.io backend or a mandatory third-party cloud service.

Examples of applications that could be built include HR, procurement, IT service management, compliance, document approvals, customer complaints and finance operations.

## 2. Product goals and scope

### 2.1 Goals

- Build the platform once and reuse it to create many applications.
- Allow every application to contain multiple workflows and pages.
- Visually design forms and workflows without requiring routine application-specific code.
- Generate forms, grids, dashboards, navigation and REST endpoints at runtime from stored metadata.
- Support UI-only, API-only and hybrid applications with shared business logic and no per-endpoint deployment.
- Support conditional UI, field validation, business rules and branching workflow paths.
- Integrate with internal SQL databases and approved APIs securely.
- Make published configurations versioned, auditable and reproducible.
- Provide a consistent, customizable, bilingual user experience (English and Arabic, including RTL).
- Operate within an organization's infrastructure, including restricted-network deployments.
- Let developers add reusable capabilities when a process exceeds the low-code component catalog.

### 2.2 Scope boundaries

| In scope | Out of initial scope |
|---|---|
| Internal multi-application platform | Full parity with Power Apps or OutSystems |
| Human-centric and automated workflows | Arbitrary code execution by business users |
| Runtime forms, configurable tables and published REST endpoints | Unrestricted SQL editors in production |
| App-level role and record access | Public SaaS billing and tenant onboarding |
| Approved API / database integrations | Native mobile app generation |
| Visual pages and dashboards | General-purpose IDE or source-code generator |
| Versioned publishing and audit | Automatic migration of every running workflow |

The primary model is a shared internal platform with application-level isolation. Separate organizations, legal entities or externally hosted tenants may require stronger isolation and are a later architectural decision.

## 3. Users and access roles

| Role | Main responsibilities |
|---|---|
| Platform administrator | Infrastructure configuration, identity, global policies, user administration and approved connectors |
| Application administrator | Application settings, menus, membership, roles and configuration |
| Application designer | Design pages, workflows, forms, rules and grid definitions within granted scope |
| Publisher / reviewer | Review changes, approve releases, publish and roll back versions |
| Business user | Start requests, submit forms, view permitted data and complete assigned tasks |
| Approver / committee member | Review tasks, vote or approve according to assignment rules |
| Supervisor | Monitor team tasks, reassign or escalate when authorized |
| Integration administrator | Register data sources and manage credentials, scopes and allowed operations |
| Auditor | Read permitted history, versions and audit events without modifying them |
| Platform developer | Maintain engines, implement trusted custom components and activities |

Roles can be combined, but production publishing and credential administration should support separation of duties. Role assignments are scoped to applications, groups or specific responsibilities; platform-wide privileges are exceptional.

## 4. System architecture

### 4.1 High-level architecture

```mermaid
flowchart TB
    U[End users] --> PORTAL[Application runtime portal]
    D[Designers and administrators] --> STUDIO[Design studio]
    STUDIO --> API[.NET Platform API]
    PORTAL --> API
    CLIENT[External API clients] --> DAPI[Dynamic API engine / runtime dispatcher]
    DAPI --> IAM
    DAPI --> APP
    DAPI --> WF
    DAPI --> INT
    DAPI --> OBS
    API --> IAM[Identity and authorization]
    API --> APP[Application and publishing service]
    API --> FORM[Form and validation service]
    API --> RULE[Business rules service]
    API --> GRID[Data grid and query service]
    API --> TASK[Task and assignment service]
    APP --> DB[(PostgreSQL)]
    FORM --> DB
    TASK --> DB
    TASK --> WF[Elsa workflow engine]
    API --> WF
    WF --> WP[Background workers]
    WF --> DB
    WF --> INT[Integration gateway]
    GRID --> INT
    INT --> EXT[(Approved external databases)]
    INT --> SVC[Approved APIs and services]
    WP --> NOTIF[Notifications / outbox delivery]
    API --> FILE[Private file storage]
    API --> OBS[Logging, metrics and tracing]
    WP --> OBS
```

### 4.2 Logical architecture

| Layer | Responsibilities |
|---|---|
| Design time | App editor, workflow graph editor, form builder, rule builder, page designer, previews and validation |
| Runtime | App shell, dynamic navigation, form renderer, grid renderer, dashboards and task inbox |
| Dynamic API service | Published route registry, request/response contracts, secure dispatch, OpenAPI and invocation lifecycle |
| Application service | App ownership, definitions, releases, dependencies and configuration APIs |
| Workflow service | Elsa definitions, activity execution, durable state, suspension and resumption |
| Task service | User assignments, task lifecycle, voting, delegation and completion |
| Data and integration service | Approved SQL queries, API calls, transformations, validation and response mapping |
| Security service | Identity, app permissions, field and record policies, secrets and audit |
| Infrastructure | Persistent database, workers, file storage, backups and monitoring |

### 4.3 Recommended deployment approach

Start with a modular .NET backend and separate background worker process rather than creating a microservice for every module. Keep internal boundaries clear so that workflow execution, notification delivery, query processing or integrations can be independently scaled later.

The Next.js frontend contains two main experiences: an administration/design studio and an end-user runtime. Both consume the same authorized APIs. Published app definitions are resolved by the backend; frontend visibility is not an authorization mechanism.

### 4.4 Multi-application hierarchy

```text
Platform
├── HR application
│   ├── Leave request workflow
│   ├── Recruitment workflow
│   ├── Employee transfer workflow
│   ├── Forms, pages and dashboards
│   └── HR roles and approved data sources
├── Finance application
│   ├── Purchase request workflow
│   ├── Expense approval workflow
│   └── Finance-specific permissions
└── IT application
    ├── Access request workflow
    ├── Incident workflow
    └── Service management dashboards

Shared infrastructure: workflow engine, form engine, dynamic API engine, rules, identity,
                      data gateway, audit, publishing and monitoring.
```

Every app-owned object has a stable identifier and an application scope. Shared templates or data sources must be explicitly granted to consuming applications; cross-app reads are not allowed by default.

## 5. Application designer and runtime

### 5.1 Application configuration

An administrator can create an application, set its name, unique slug, description, icon, logo, localization, theme and default landing page, then configure navigation and application membership.

Each app supports:

- Multiple independent and reusable workflows.
- Standalone pages and forms, including pages not associated with a workflow.
- Nested menus, links, routes and role-based navigation.
- Shared and app-specific form, rule and grid definitions.
- Dashboards, charts, notifications and reports.
- Approved integrations, record ownership and permissions.
- Draft, test, published and archived states.

### 5.2 Dynamic runtime

A generic app shell resolves the requested application and its published release. A page renderer loads component definitions and renders registered React components. A workflow task page loads the exact form version and permitted actions associated with the task. The backend returns only authorized data and actions.

A configuration change becomes visible after publishing; no frontend or backend code rebuild is needed for changes that use existing component types. Adding a new trusted component, connector or activity may still require a software release.

### 5.3 Component extensibility

Components are registered by type and include a schema, designer controls, runtime renderer, server-side validation contract and version. Examples: form, grid, chart, KPI card, button, text, image, workflow history, file viewer and custom business widgets. Unknown or incompatible component types must fail release validation rather than break a published page.

## 6. Visual workflow designer

### 6.1 Designer capabilities

The workflow editor provides a drag-and-drop canvas, zoom, pan, connections, configurable activity panels, validation messages, undo/redo, and draft saving. Each node exposes typed inputs, outputs and outgoing transitions. Designers can attach forms, assignment rules, SLA policies and conditions to human tasks.

React Flow is proposed for a unified custom interface. Elsa Studio is an alternative for initial experiments and engine administration. If React Flow is selected, a translation layer must convert the approved graph into Elsa-compatible workflow definitions; React Flow itself does not execute workflows.

### 6.2 Workflow activity catalog

| Activity | Behavior |
|---|---|
| Start / End | Begin or terminate an instance with an explicit outcome |
| HTTP Entry | Receive validated input from a published runtime endpoint |
| HTTP Result | Define a mapped synchronous result or asynchronous execution outcome |
| Human Task | Persist a task and wait for authorized completion |
| Approval | Approve, reject, return for correction or cancel where allowed |
| Condition / Switch | Select a path using typed rule results |
| Parallel Fork / Join | Start concurrent branches and synchronize according to join policy |
| Poll / Vote | Collect decisions from an assigned group and evaluate a quorum rule |
| API Call | Invoke a registered API operation |
| Database Action | Execute an approved query or command |
| Set Variable | Update typed workflow context |
| Notification | Queue email, in-app or other approved channel delivery |
| Timer | Suspend until a date or duration expires |
| SLA / Escalation | Reassign or notify when a deadline is missed |
| Sub-workflow | Call a published reusable workflow with defined inputs and outputs |
| File Action | Validate, store or retrieve an authorized file |
| Event / Webhook Wait | Wait for a correlated, authenticated event |
| Custom Activity | Invoke a developer-registered activity |

### 6.3 Execution model

1. An authorized user, authenticated API client or approved event/schedule starts a published workflow through a configured entry point.
2. The platform creates an instance, pins its workflow version and initial context, and requests execution from Elsa.
3. Automated nodes run using validated input mappings.
4. A human node creates a durable task and suspends the workflow through an Elsa-supported waiting mechanism.
5. The user receives a task, loads the pinned form, submits data and selects an allowed action.
6. The backend checks assignment, authorization, schema, business rules and task state; accepted completion is persisted atomically with an outbox event.
7. A worker resumes the correct workflow continuation. The next node is chosen from the validated outcome and variables.
8. The process repeats until completion, cancellation or an unrecoverable fault.

The exact Elsa persistence/bookmark APIs and definition format must be validated against the selected Elsa version in the proof of concept. No custom runtime should independently advance the workflow graph in competition with Elsa.

### 6.4 Instance reliability

- Durable suspension across process restarts and deployments.
- Typed variables and explicit data mappings between activities.
- Idempotency keys for task completion and externally visible actions.
- Optimistic concurrency to prevent two users completing the same single-owner task.
- Configurable retry policy for transient integration failures, with backoff and retry limits.
- No automatic retry of irreversible external writes unless the operation is known to be idempotent.
- Incident view for failed steps, controlled retries, cancellation and manual intervention with an audit trail.
- Explicit parallel join behavior, cancellation semantics and timeout handling.
- Correlation identifiers for external events and end-to-end traces.

### 6.5 Graph validation before publication

Check for missing entry nodes, disconnected nodes, invalid transitions, unresolved references, unreachable required outcomes, accidental unbounded cycles, invalid expressions, incompatible mappings and human steps with no assignment policy. Deliberate loops must have a defined termination or operational control. Parallel branches and sub-workflows require explicit validation of their lifecycle and failure behavior.

## 7. Dynamic form engine

### 7.1 Form.io integration

Embed the open-source Form.io frontend builder and renderer inside the platform's React UI. Store definitions in PostgreSQL and retrieve them through the .NET backend. Form.io's hosted service, commercial server and MongoDB are not assumed to be required for this design. Package licensing, offline assets and supported component behavior must be checked for the pinned versions before implementation.

The designer creates JSON schemas; runtime uses the corresponding published schema to generate the form. Platform-specific configuration (permissions, data bindings and task actions) is maintained separately from vendor-specific schema properties where practical.

### 7.2 Form capabilities

| Category | Requirements |
|---|---|
| Basic inputs | Text, text area, number, currency, date/time, dropdown, radio, checkbox |
| Advanced inputs | Repeating rows, editable data grids, file uploads, lookup controls and custom components |
| Layout | Columns, sections, tabs, panels, wizard steps and responsive layout |
| Validation | Required, length, range, regex, cross-field conditions and trusted server-side checks |
| Conditional behavior | Show/hide, enable/disable, read-only, required and default values based on context |
| Data binding | Approved API lookups, prepopulation, workflow variables and cascading dropdowns |
| Calculations | Typed derived values, totals and date calculations |
| Localization | Arabic / English labels, validation messages and RTL layouts |
| Styling | Platform branding, theme tokens, typography, spacing and accessible controls |
| Persistence | Draft saving, submission, version references, history and file metadata |

### 7.3 Form per workflow step

A workflow step references a published form version, an input/output mapping, field policies and allowed actions. Different steps can use completely different forms or reuse a common form with different permissions. A manager can review original input as read-only while entering approval comments in separate fields. A finance user can add internal information without exposing it to the requester.

Standalone forms can submit data through approved commands or start workflows. Forms do not directly access external database credentials or unrestricted endpoints.

### 7.4 Illustrative form definition

```json
{
  "schemaVersion": 1,
  "applicationKey": "procurement",
  "formKey": "purchase-request",
  "version": 1,
  "renderer": "formio",
  "schema": {
    "display": "form",
    "components": [
      {
        "type": "select",
        "key": "requestType",
        "label": "Request type",
        "input": true,
        "dataSrc": "values",
        "data": {"values": [{"label": "Equipment", "value": "equipment"}, {"label": "Software", "value": "software"}]},
        "validate": {"required": true}
      },
      {
        "type": "number",
        "key": "amount",
        "label": "Amount (EGP)",
        "input": true,
        "validate": {"required": true, "min": 1}
      },
      {
        "type": "textarea",
        "key": "justification",
        "label": "Business justification",
        "input": true
      }
    ]
  },
  "platformRules": ["purchase-justification-required"]
}
```

The outer envelope is a proposed platform contract; the inner schema is an illustrative Form.io-compatible structure. It is not a tested complete import file.

### 7.5 Validation and security boundary

Client-side checks provide immediate feedback, but the backend is authoritative. Define a supported component and validation subset and map it to server-side validators. Reject unrecognized constraints at publish time. For business-critical computed values, re-compute on the server. Strip or reject fields the actor cannot write; never trust hidden fields, client-supplied roles, calculated totals or workflow outcomes. Return structured validation messages keyed by field.

Disable arbitrary custom JavaScript, HTML injection and unrestricted remote components in untrusted form definitions. Where advanced behavior is needed, use typed rules or developer-registered functions. Verify that vendor-specific expression and template mechanisms cannot bypass this policy.

## 8. Business rules and expressions

### 8.1 Rules engine

Provide a visual condition/action editor and a constrained, typed expression language. Conditions can reference permitted form values, authenticated user attributes, workflow variables and approved lookup results. Support nested AND/OR/NOT groups and operators such as equals, greater than, contains, in-list, empty and date comparison.

| Rule type | Example |
|---|---|
| Form visibility | Show license details when request type is software |
| Form validation | Require justification when amount exceeds EGP 10,000 |
| Routing | Require director approval for requests above EGP 50,000 |
| Assignment | Assign manager review to the requester's department manager |
| SLA | Escalate a task after 48 hours |
| Voting | Pass when three distinct eligible members approve |
| Calculation | Calculate total from quantity and approved unit price |

### 8.2 Example rule contract

```json
{
  "key": "purchase-justification-required",
  "condition": {"field": "amount", "operator": "gt", "value": 10000},
  "action": {"type": "requireField", "field": "justification"},
  "message": "Business justification is required above EGP 10,000."
}
```

This is a proposed schema, not a native Elsa or Form.io format. Define deterministic handling of nulls, currency, dates, precision and rule priority. Prevent arbitrary .NET or JavaScript expression execution; a rules library alone is not a security sandbox. The same business rule must produce consistent results in preview, UI and backend execution. Test cases should be attached to complex rules before publication.

## 9. Dynamic data grids

### 9.1 Configuration and behavior

A generic grid renderer displays approved data sources without requiring a dedicated React page for each table. Designers configure columns, labels, formatting, keys, filters, sorting, grouping, aggregates, default page size, visibility, row actions and export policies.

| Feature | Requirement |
|---|---|
| Pagination | Server-side pagination for large datasets; bounded page size |
| Sorting and filtering | Typed operators and allowlisted columns; stable ordering |
| Grouping | Expandable groups and group-level counts or aggregates |
| Search | Search configured columns without exposing unrestricted queries |
| Formatting | Currency, dates, percentages, badges and conditional styles |
| Row actions | Open details, start a workflow, edit or execute an approved operation |
| Editing | Optional per-column editing with permissions and concurrency checks |
| Export | Authorized CSV/Excel export with row limits and background processing for large jobs |
| Refresh | Manual or controlled polling; optional event-driven invalidation |
| Layout | Column resizing, visibility, ordering and responsive behavior |

AG Grid and TanStack Table are candidate renderers. If advanced grouping and server-side features require commercial AG Grid modules, either budget for licensing or implement the required behavior using a permissively licensed alternative. Do not assume every advertised feature is in the free edition.

### 9.2 Query contract

```json
{
  "page": 1,
  "pageSize": 25,
  "sort": [{"field": "createdAt", "direction": "desc"}],
  "filters": [{"field": "status", "operator": "eq", "value": "Pending"}],
  "groupBy": ["department"]
}
```

The backend validates field names, operators, maximum page sizes, supported aggregation functions and caller permissions. It builds a parameterized provider-specific query or maps the request to a registered API operation. Application and record restrictions are applied before filtering, aggregation and exports. Grouped responses must define whether pagination applies to groups or records and must avoid misleading totals. Large datasets may require cursor pagination rather than offset pagination.

### 9.3 Polling

A grid or dashboard may refresh its data through controlled polling. API polling is separate from a workflow voting poll. Refresh intervals, rate limits, backoff, request cancellation and refresh-on-visibility should be configurable. Prefer event-driven updates for expensive or highly concurrent data sources where supported.

## 10. Integration and data source engine

### 10.1 Approved connectors

| Connector | Intended use |
|---|---|
| REST / HTTP | Read or modify data through internal and external APIs |
| Oracle | Existing enterprise database views and approved procedures |
| PostgreSQL | Application and enterprise data |
| SQL Server | Enterprise reporting and transactional operations |
| SOAP | Legacy service integration through adapters |
| Webhooks | Receive authenticated, correlated events |
| SMTP | Email notifications |
| Kafka / message queues | Event publishing and consumption through optional adapters |
| File storage | Secure attachments and documents |

The connector SDK should expose a standard operation contract with typed input/output schemas, timeout, retry policy, authentication reference, permissions, logging policy and health check.

### 10.2 Data access design

Integration administrators register a connection and approved operations. Application designers select these operations and map inputs and outputs; they do not receive passwords, unrestricted SQL consoles or arbitrary network access.

For relational databases, use least-privilege service accounts, read-only views for browsing, parameterized queries, explicitly authorized stored procedures or commands, bounded timeouts and connection pooling. Any advanced SQL configuration is restricted to a trusted engineering or integration role, reviewed and deployed as a controlled definition. For write operations, enforce business rules and transaction semantics rather than allowing generic table updates.

For HTTP connectors, enforce approved hosts, paths and methods; block unauthorized private endpoints and redirect bypasses; validate TLS and response sizes; mask sensitive data; use scoped credentials. On-premises deployments may intentionally access private network services, so the allowlist must explicitly identify them rather than permitting arbitrary private-network access.

### 10.3 Mapping and failure handling

Map form fields or workflow variables to connector parameters, validate requests, execute through the server, validate returned data, and map results back into typed variables. Integration calls must not block database transactions unnecessarily. Record correlation IDs, duration, response status and safe error details. Support controlled retry, circuit breaking and manual recovery where appropriate.

Store secret references in definitions, not secret values. Use a dedicated secret store or protected deployment configuration with rotation and restricted access. No secrets in browser bundles, form schemas, audit logs or exported app packages.

## 11. Page and dashboard designer

The page designer allows administrators to assemble responsive pages from registered components. A page is stored as metadata describing sections, layout, components, properties, bindings and permissions.

Supported building blocks should include headings, rich text with sanitization, cards, grids, charts, filters, action buttons, forms, tabs, workflow status, task inbox, notification lists and approved custom widgets. Dashboards can display counts, trends, SLA metrics and business data with user-aware filtering.

Example page definition (proposed):

```json
{
  "key": "procurement-overview",
  "title": {"en": "Procurement", "ar": "المشتريات"},
  "layout": {"type": "responsiveGrid", "columns": 12},
  "components": [
    {"type": "kpi", "key": "pending", "span": 4, "dataSource": "pending-request-count"},
    {"type": "chart", "key": "trend", "span": 8, "dataSource": "monthly-request-trend"},
    {"type": "dataGrid", "key": "requests", "span": 12, "gridRef": "my-purchase-requests"}
  ]
}
```

The designer must provide previews at desktop, tablet and mobile breakpoints, theme preview, keyboard-accessible controls and validation of all references. Puck or a custom schema-driven React builder can be evaluated; a restricted component catalog is preferable to an unrestricted page scripting system.

## 12. Human tasks, voting and notifications

### 12.1 Unified task inbox

Users have a central inbox across applications, with filters for app, due date, priority, status and task type. Each task contains its title, request reference, assignment, available actions, due date, form version and relevant workflow history. Users may save drafts, attach files, submit, approve, reject or return items only if the current step permits the action.

Typical task states: `Available`, `Claimed`, `InProgress`, `Completed`, `Cancelled`, `Expired`. Overdue is normally a derived indicator, not a terminal state. A workflow can remain suspended without holding a web request or process thread.

### 12.2 Assignment strategies

Support direct user assignment, role/group assignment, requester manager, department manager, rule-based assignment, claimable queues and parallel tasks. Define whether a group task needs one claimant, all members or a quorum. Delegation and reassignment require authorization and preserve history. Assignment resolution and membership snapshots must be explicit for voting and long-running tasks.

### 12.3 Poll / committee activity

A poll activity collects independent votes from eligible users. Its definition specifies the voters, options, quorum, approval threshold, deadline, abstention policy, whether changes are allowed before closure, and how ties or incomplete responses are handled.

Example: a committee contains five eligible members; three approvals are required. When three distinct voters approve, the activity closes and advances. If three approvals become impossible, it may close as rejected according to its policy. Late votes are rejected after closure. Each vote is tied to an authenticated identity and audited; duplicate votes cannot increase the count. Confidentiality or anonymity requires a separate design and must not be implied by the ordinary voting component.

### 12.4 Notifications

Generate in-app and email notifications for task assignment, approval, rejection, reminders, deadlines, delegation and failures. Templates support localization and safe placeholder substitution. Delivery is asynchronous through a durable outbox with retry and deduplication. Notification links must re-check authentication and authorization. A failed email must not cause a successful workflow transaction to be repeated.

## 13. Security and isolation

### 13.1 Identity and authorization

Integrate with an enterprise identity provider through OIDC or another supported federation approach. Keycloak, Active Directory-backed identity or an existing enterprise SSO provider are candidates. Use centrally managed identities and app-scoped roles. Every runtime API checks permissions server-side; a hidden button or field is not a security boundary.

| Scope | Example |
|---|---|
| Platform | Manage shared connectors and global policies |
| Application | Open or administer procurement |
| Definition | Edit a workflow or publish a form |
| Page / component | View a dashboard or initiate an action |
| Workflow / task | Start, claim, approve, retry or cancel |
| Runtime API endpoint | Invoke a specific published method and route under explicit caller scopes and record/field policies |
| Record | Read requests owned by the caller or their permitted department |
| Field | Read salary information or edit an internal reviewer field |
| Data operation | Execute a particular approved query or command |

Deny by default. Apply field-read policies before returning data, and field-write policies before accepting changes. Apply record restrictions to counts, searches, exports, histories and dashboard aggregates as well as ordinary records.

### 13.2 Application isolation

- Store `application_id` on app-owned definitions, records, tasks, audit entries and releases.
- Enforce scope at API, service and repository levels; use scoped foreign keys or equivalent constraints to prevent cross-app references.
- Consider PostgreSQL row-level security as defense in depth after validating connection-pool behavior and service roles.
- Include app identity in cache keys, background messages, object storage prefixes and integration grants.
- Explicitly authorize cross-app references, shared components and shared data sources.
- Test direct-object-reference attacks by changing application, task, record and form IDs.

Logical app isolation is not equivalent to dedicated infrastructure or independent tenant databases. For unrelated organizations with strong confidentiality or regulatory requirements, assess separate databases, execution environments and identity boundaries.

### 13.3 Additional controls

Use TLS, secure session/token handling, CSRF protections where applicable, content security policy, sanitization, rate limiting, least-privilege database accounts, encryption at rest where required, dependency scanning and secrets rotation. Disallow arbitrary scripts and executable code in uploaded app definitions. Validate file size, extension, content type and actual file signature; quarantine and scan files before access. Serve attachments through authorized endpoints or short-lived access links. Treat imported definitions as untrusted input and validate them before activation.

### 13.4 Audit

Capture actor, application, action, resource, UTC timestamp, correlation ID, result and relevant version references. Audit workflow starts, form submissions, task actions, votes, rule changes, publishing, grants, connector changes, retries and administrative access. Mask secrets and sensitive field values according to policy. Restrict audit writes to trusted services, protect history from unauthorized modification, and define retention and legal requirements separately from debug logs.

## 14. Versioning, publishing and deployment lifecycle

```mermaid
stateDiagram-v2
    [*] --> Draft
    Draft --> InReview: Submit for review
    InReview --> Draft: Changes requested
    InReview --> Approved: Approve
    Approved --> Published: Publish validated release
    Published --> Superseded: Publish newer release
    Superseded --> Published: Controlled rollback
    Published --> Archived: Retire application/version
```

### 14.1 Immutable releases

Maintain editable drafts and immutable published versions. An application release is a manifest referencing exact versions of its pages, workflows, forms, rules, grids, component requirements, dynamic endpoint versions, API schemas, authorization policies and integration contracts. Publishing validates all references and permissions and switches the active release atomically. Concurrent edits use revision checks to prevent accidental overwrites.

### 14.2 Running instances

At workflow creation, pin the workflow version and all applicable dependencies, including forms and rules. Existing instances continue against those versions even after an app publishes a newer release. Rollback changes the default for new instances; it does not silently revert completed actions or migrate existing instances.

An explicit instance migration may be supported later with a mapping between old and new steps and variables, dry-run validation, business approval and audit. The system must preserve old executable definitions until no active instance depends on them, subject to retention rules.

### 14.3 Environments and promotion

Support development/test/production environments, or equivalent controlled configuration stages. Application packages export definitions, stable keys, dependency manifests and version metadata, excluding credentials and production submissions. Target environments resolve connection references independently. Validate package compatibility, required components, permissions and dependencies before import or publication.

## 15. Data model and persistence

### 15.1 Main entities

| Entity | Purpose / important fields |
|---|---|
| Application | ID, slug, metadata, status, active release |
| ApplicationRelease | App ID, release number, manifest, status, publisher, timestamp |
| PageDefinition / PageVersion | Stable key, localized title, layout schema, immutable version |
| WorkflowDefinition / WorkflowVersion | Stable key, graph JSON, Elsa definition reference, version |
| ApiEndpointDefinition / ApiEndpointVersion | App scope, method, route pattern, API major version, input/output schemas, target, mappings, policies, immutable revision |
| ApiInvocation / ApiExecution | App and endpoint version, caller, correlation, status, timestamps, optional workflow instance reference, sanitized outcome |
| ApiIdempotencyRecord | Scoped key, request fingerprint, invocation reference, expiry and durable result reference |
| FormDefinition / FormVersion | Stable key, form schema JSON, validation policy, version |
| RuleDefinition / RuleVersion | Conditions, actions, scope, version |
| GridDefinition / GridVersion | Columns, source references, filter/group/export policy |
| DashboardDefinition / Version | Widget configuration and data bindings |
| DataSource / DataOperation | Connector type, credential reference, input/output contracts, permissions |
| WorkflowInstance | App and release IDs, workflow version, Elsa instance reference, status, owner |
| WorkflowTask | Instance ID, step key, form version, assignee policy, status, due date, revision |
| TaskAssignment | Task ID, user/group, assignment state, assigned timestamp |
| Vote | Poll/task ID, voter identity, choice, timestamp, revision |
| FormSubmission | Task/instance or standalone context, schema version, payload, actor, timestamp |
| BusinessRecord | App scope, record type, structured metadata and permitted payload |
| Attachment | App/record scope, storage reference, file metadata and scan status |
| Role / Permission / RoleAssignment | Scoped roles and policy grants |
| Notification | Recipient, template, delivery status and correlation |
| OutboxMessage | Event type, payload, deduplication key, delivery state |
| AuditEvent | Actor, app, resource, action, timestamp, outcome and correlation |

Elsa owns its native execution persistence. The platform stores its own app, task and business projections with references to Elsa rather than attempting to replace its internal workflow state. Define reconciliation and consistency boundaries between the two stores.

### 15.2 Conceptual relationships

```mermaid
erDiagram
    APPLICATION ||--o{ APPLICATION_RELEASE : publishes
    APPLICATION ||--o{ WORKFLOW_DEFINITION : owns
    WORKFLOW_DEFINITION ||--o{ WORKFLOW_VERSION : versions
    APPLICATION ||--o{ API_ENDPOINT_DEFINITION : owns
    API_ENDPOINT_DEFINITION ||--o{ API_ENDPOINT_VERSION : versions
    API_ENDPOINT_VERSION ||--o{ API_INVOCATION : receives
    APPLICATION ||--o{ FORM_DEFINITION : owns
    FORM_DEFINITION ||--o{ FORM_VERSION : versions
    APPLICATION_RELEASE ||--o{ WORKFLOW_INSTANCE : pins
    WORKFLOW_VERSION ||--o{ WORKFLOW_INSTANCE : executes
    WORKFLOW_INSTANCE ||--o{ WORKFLOW_TASK : generates
    FORM_VERSION ||--o{ WORKFLOW_TASK : renders
    WORKFLOW_TASK ||--o{ TASK_ASSIGNMENT : assigns
    WORKFLOW_TASK ||--o{ FORM_SUBMISSION : receives
    WORKFLOW_TASK ||--o{ VOTE : collects
```

The diagram represents the workflow-related core; standalone submissions and optional forms on non-form tasks require nullable or alternate relationships in the physical model. Release dependencies are represented through an explicit manifest or join entities.

### 15.3 Storage strategy

Use PostgreSQL relational columns for identifiers, states, ownership, timestamps and relationships; use JSONB for dynamic definitions and appropriately sized submission data. Index frequently queried app, owner, status, due date and version columns. Do not treat a single unindexed JSONB table as the solution for all business reporting. For high-volume or regulated business entities, allow typed relational projections or approved external systems of record with explicit mapping and synchronization.

Keep files in private object storage rather than storing large binaries in workflow variables. Define data retention, archiving and deletion policies by data classification. Use UTC internally and localize display times.

### 15.4 Architecture note — data-model-first persistence

**Recommendation for EGX (working name: EGX Forge):** Adopt a hybrid, data-model-first persistence architecture. Generate physical database tables from reusable business entities, not automatically from individual forms. This is a proposed architectural decision for stakeholder review, not a mandatory implementation commitment or an approved database migration policy. It refines the storage strategy in Section 15.3.

Forms describe how users enter and view information; workflows describe how a process runs; endpoints describe how systems interact; data models define what business information is stored. Keep these definitions independent, versioned and linked through explicit field and operation mappings.

```mermaid
flowchart TD
    F[Dynamic forms] --> D[Data Model Engine]
    W[Elsa workflows] --> D
    A[Dynamic REST endpoints] --> D
    G[Data grids and reports] --> D
    D --> R[Managed relational tables]
    D --> J[JSONB flexible data and snapshots]
    D --> E[Approved external systems of record]
```

#### Visual Data Model Designer

Introduce a dedicated designer that allows authorized users to create and publish reusable business entities independently of the forms that consume them. Proposed capabilities include:

- Entity and field definitions, stable identifiers, display labels, typed columns, defaults, nullability, required fields and validation constraints.
- Primary keys, foreign keys, one-to-one, one-to-many and many-to-many relationships, unique constraints and indexes.
- Automatic generation of physical PostgreSQL tables and controlled schema migrations from approved model definitions.
- Optional dedicated database schemas per application, with explicit cross-application sharing policies. Schema separation alone is not sufficient access control.
- Mapping to approved existing database tables, views or external APIs without automatically altering externally owned schemas.
- Reusable mappings across Form.io forms, Elsa workflows, generated REST endpoints, grids and dashboards.
- Optional generation of CRUD operations and API contracts, disabled by default until explicitly configured, authorized and published.
- Versioned model definitions, migration plans and audit history, with dependency checks before publication.

A form can create or update an existing business entity, operate on several related entities through an approved transactional operation, or remain a transient workflow form with no dedicated physical table. Where appropriate, the designer can retain an immutable submission snapshot separately from the canonical business record. Avoid creating duplicate business records merely because a workflow has several steps.

#### Recommended storage policy

| Data category | Recommended storage |
|---|---|
| Durable business records | Typed relational tables generated from approved data models |
| Entity relationships | Foreign keys and junction tables |
| Form, workflow and endpoint definitions | Versioned JSONB metadata and relational identifiers |
| Temporary workflow variables and flexible attributes | JSONB, with appropriate size and retention limits |
| Form submission history | Versioned JSONB snapshots with access controls and retention policies |
| Approval decisions, votes and audit history | Dedicated relational tables with immutable event history where appropriate |
| Existing authoritative enterprise records | Approved external databases or APIs with explicit mappings |
| Attachments | Private object storage with relational metadata |

#### Example: procurement application

A single `PurchaseRequest` model can be used throughout multiple workflow steps. Related `PurchaseRequestItem`, `Supplier` and `ApprovalDecision` entities may have their own tables when justified by their business relationships.

| Workflow form | Business operation |
|---|---|
| Employee request | Create the purchase request and its line items |
| Manager approval | Record a decision and update the request state |
| Finance review | Update approved budget information |
| Procurement review | Associate supplier and procurement details |
| Final approval | Record the final decision and transition the request status |

The five forms do not generate five separate business tables. Each step uses explicitly permitted operations against the same canonical request, while decisions and form snapshots retain their own audit history. A dynamically published endpoint can initiate or query the same request using the same validation and authorization policies.

#### Design and publishing flow

1. Create the application and define its business entities, fields and relationships.
2. Preview generated schema changes and approve and publish the model version.
3. Design forms and bind individual fields to permitted model properties and operations.
4. Create workflows that invoke validated create, read and update operations.
5. Optionally design and publish REST endpoints, grids and reports using the same models.
6. Test field mappings, role permissions, record isolation and compatibility with existing workflow versions before releasing the application.

#### Database migration and security safeguards

- Generate a reviewable schema diff and migration plan rather than executing DDL whenever a form is edited. Draft changes must not alter production tables.
- Require authorized approval, dependency and compatibility checks, and a tested backup/recovery plan before production migrations. Use additive or expand-and-contract changes where running workflow versions still depend on older fields.
- Never silently drop columns, truncate records or apply incompatible type conversions. Retire obsolete fields explicitly; destructive changes require a separate approved plan. Rolling back an application definition does not necessarily reverse a database migration safely.
- Run migrations with a restricted migration identity separate from the normal application runtime database identity. Generate identifiers from validated metadata and use parameterized queries for data values.
- Enforce application, record, operation and field-level permissions on the backend; UI visibility is not authorization. Apply typed validation, constraints and concurrency checks consistently across forms, workflows and APIs.
- Keep external side effects and model changes within documented consistency boundaries; use transactions for local atomic updates and durable, idempotent operations for external integrations.

**Acceptance criteria for the proposed enhancement:** multiple forms and a REST endpoint can safely share a model; publishing a model produces its approved physical table and constraints; changing only a form layout does not change the database schema; model migrations are auditable and compatible with pinned workflow releases; unauthorized cross-application access and field updates are rejected.

The model designer, migration compiler, model-to-form bindings and permission-aware data service require custom implementation. Form.io and Elsa do not provide this complete shared persistence layer automatically. Validate the design with a representative EGX pilot before choosing the final storage policy and implementation scope.

## 16. API design

All endpoints below are proposed contracts, not existing Elsa or Form.io endpoints. Use consistent errors, authenticated principals, application scopes, request limits, correlation IDs and API versioning. The backend resolves application permissions independently of client-supplied identifiers.

| Method and route (relative to `/api/v1`) | Purpose |
|---|---|
| `POST /applications` | Create application |
| `GET /applications` | List permitted applications |
| `GET /applications/{appId}/runtime` | Load authorized published app shell |
| `GET /applications/{appId}/pages/{pageKey}` | Resolve authorized page |
| `POST /applications/{appId}/workflows` | Create workflow draft |
| `PUT /applications/{appId}/workflows/{id}/draft` | Save graph with concurrency check |
| `POST /applications/{appId}/workflows/{id}/validate` | Validate graph and dependencies |
| `POST /applications/{appId}/forms` | Create form draft |
| `PUT /applications/{appId}/forms/{id}/draft` | Save form schema |
| `POST /applications/{appId}/releases/validate` | Validate candidate release |
| `POST /applications/{appId}/releases` | Publish approved release |
| `POST /applications/{appId}/workflows/{key}/instances` | Start published workflow |
| `GET /me/tasks` | Unified authorized task inbox |
| `GET /tasks/{id}` | Read task and allowed actions |
| `POST /tasks/{id}/claim` | Claim available task |
| `PUT /tasks/{id}/draft` | Save permitted draft values |
| `POST /tasks/{id}/complete` | Validate and complete task |
| `POST /tasks/{id}/votes` | Submit an authorized vote |
| `GET /instances/{id}/history` | Authorized process history |
| `POST /applications/{appId}/grids/{key}/query` | Execute validated grid query |
| `POST /applications/{appId}/grids/{key}/exports` | Request authorized export |
| `POST /applications/{appId}/operations/{key}/execute` | Run approved operation when directly permitted |
| `GET /admin/incidents` | View permitted execution incidents |
| `POST /admin/incidents/{id}/retry` | Controlled retry of eligible incident |

### 16.1 Example task completion

```http
POST /api/v1/tasks/8c4d4e20/complete
Idempotency-Key: 8d8d6a11-0c02-4fc7-b9a1-1ab9b760c852
Content-Type: application/json
```

```json
{
  "expectedRevision": 4,
  "action": "approve",
  "data": {"reviewComment": "Budget confirmed."}
}
```

Illustrative accepted response:

```json
{
  "taskId": "8c4d4e20",
  "status": "Completed",
  "workflowStatus": "ResumePending",
  "revision": 5
}
```

`ResumePending` indicates a durable completion accepted for asynchronous workflow resumption, not a guarantee that the next step has already run. Use conflict responses for stale revisions or invalid state and field-keyed errors for validation failures. Duplicate idempotency keys must not create duplicate tasks or external operations; a key reused with a different payload should be rejected.

### 16.2 Dynamic API Engine — runtime-generated business endpoints

The Dynamic API Engine is a first-class platform module, separate from the fixed platform management APIs in Section 16. It lets an authorized designer expose a published workflow or approved data operation as a REST endpoint without writing application-specific controllers, compiling code, or restarting the backend. An application can be UI-only, API-only, or hybrid. Forms are optional for automated workflows; human steps may still use forms, or receive authorized task-completion requests from external clients.

#### 16.2.1 Interaction and trigger types

| Type | Behavior |
|---|---|
| Form | A user starts or completes a workflow through a generated UI. |
| HTTP endpoint | A client sends a request conforming to a published API contract. |
| Webhook | An external event starts or resumes a correlated workflow. |
| Schedule | A timer or calendar trigger starts a published workflow. |
| Message queue | A trusted connector receives a message and starts or resumes a workflow. |
| Hybrid | A workflow uses any combination of authorized entry points, human tasks and automated activities. |

One workflow may have multiple explicitly configured entry points. Each entry point has its own input mapping, access policy and response contract. All channels invoke the same authoritative business validation and execution services. They must not bypass application scope, field permissions, approval rules or instance state checks.

#### 16.2.2 Visual endpoint designer

The design studio provides an API catalog and an endpoint editor with the following configurable settings:

| Setting | Design-time capability |
|---|---|
| Identity | Stable endpoint key, name, description, app ownership and tags |
| Route | HTTP method (GET, POST, PUT, PATCH, DELETE), relative path, major API version |
| Inputs | Typed path/query/header/body fields, required values, defaults, nested objects and arrays |
| Validation | JSON Schema subset, size/range limits, formats, permitted values and shared business rules |
| Mapping | Explicit mapping from validated request and trusted caller context to workflow inputs |
| Target | Published workflow entry point or approved data operation |
| Execution | Synchronous with deadline, or durable asynchronous execution |
| Outputs | Response schemas, status codes, field mapping and approved response headers |
| Authorization | Authenticated users or service identities, required scopes/roles and record policies |
| Traffic policy | Rate limit, concurrency limit, timeout, payload limit and idempotency requirements |
| Documentation | Description, examples, OpenAPI schema, deprecation and API version metadata |
| Testing | Schema validation, isolated test execution, response preview and failure diagnostics |

Provide a visual schema editor rather than requiring designers to write JSON. Allow advanced authorized designers to import supported JSON Schema/OpenAPI definitions after validation. Imported specifications are configuration only; they must never automatically authorize external services or executable code. Route path patterns are constrained to supported literal segments and typed parameters; no arbitrary regular expressions or catch-all routes authored by designers in the initial release.

#### 16.2.3 Runtime routing architecture

Recommended initial implementation: a fixed, reserved ASP.NET Core route prefix such as `/api/runtime/{appSlug}/v{major}/...` routes requests to a metadata-driven dispatcher. The dispatcher looks up the method and normalized path in a registry of active, published endpoint definitions. The external endpoint becomes callable immediately after publication and registry synchronization; it does not require generation of C# source files, controllers or assemblies. A custom ASP.NET Core `EndpointDataSource` with change notifications is an alternative if native per-route framework metadata is required, subject to a proof of concept.

Elsa's HTTP activities (such as `HttpEndpoint` and `WriteHttpResponse`, depending on the selected version) can implement HTTP-triggered workflow behavior. The platform should own the public API boundary, policies, routing, validation, documentation and release lifecycle. The preferred dispatcher invokes Elsa through a supported execution interface; if Elsa's own HTTP routing is selected, prevent duplicate public routes and ensure equivalent platform security. Verify the precise Elsa version and hosting behavior in Phase 0.

```mermaid
flowchart TD
    CLIENT[External client or generated UI] --> GATE[API gateway / ASP.NET Core runtime ingress]
    GATE --> REG[Published endpoint registry]
    REG --> AUTH[Authentication and scoped authorization]
    AUTH --> VAL[Request schema and business validation]
    VAL --> MAP[Trusted input mapping]
    MAP --> EXEC{Target and execution mode}
    EXEC -->|Workflow| ELSA[Elsa workflow engine]
    EXEC -->|Approved operation| DATA[Data and integration gateway]
    ELSA -->|Human step| TASK[Task inbox and optional dynamic form]
    ELSA -->|Async| JOB[Durable execution / outbox]
    ELSA -->|Sync| RESP[Response mapping and validation]
    DATA --> RESP
    JOB --> ACCEPT[202 Accepted and authorized status URL]
    RESP --> CLIENT
    ACCEPT --> CLIENT
    GATE --> OBS[Audit, metrics and tracing]
    ELSA --> OBS
```

Use a deterministic route registry with collision detection, reserved-path protection, normalized parameter patterns and a unique active binding per application, major version, method and route shape. An active application release pins the endpoint version, schema, target workflow/operation, policies and response mapping. Registry caches are keyed by release revision; all backend replicas must converge on the active release. Reject requests or resolve from authoritative storage when a replica cannot establish a valid active configuration. Never expose drafts through production ingress.

#### 16.2.4 Execution modes and response handling

- **Synchronous:** for short, bounded automated workflows and approved queries. Return an explicit mapped response before the configured deadline. Do not keep an HTTP connection open waiting for human approval, scheduled events or unbounded external operations. Reject incompatible synchronous graphs at publish time where detectable and enforce runtime deadlines.
- **Asynchronous:** accept a validated request, persist a durable execution record and start the workflow via an idempotent dispatch mechanism. Return `202 Accepted` with an execution identifier and authorized status URL. A client can poll the status endpoint or receive a configured authenticated callback/event. A 202 response means acceptance, not business completion.
- **Task completion:** expose a separately authorized endpoint/action to complete or vote on an existing task. Resolve the instance, pinned schema, task assignment and permitted outcome on the server. Require expected revision and deduplicate retries. Never allow callers to submit an arbitrary Elsa bookmark ID or jump to a workflow node.
- **Cancellation and timeout:** distinguish request cancellation from workflow cancellation. After an asynchronous start or an external side effect, a disconnected client must not be treated as proof that execution was rolled back. Offer audited cancellation where supported and reconcile uncertain external outcomes.

GET endpoints must be safe/read-only in business semantics. PUT and DELETE should be idempotent in effect, and retry-sensitive POST/PATCH actions should support explicit idempotency keys. Define deduplication scope (app, endpoint version or stable contract, caller, key), retention and request fingerprint. A reused key with a different payload returns a conflict. Use transactional outbox and downstream idempotency to handle crashes; do not promise universal exactly-once delivery.

Map outputs explicitly; never serialize the entire workflow variable bag or internal exception. Validate response shape and apply record/field authorization. Use consistent HTTP status semantics: 200/201/204 for successful synchronous operations as applicable, 202 for accepted async requests, 400 for malformed input, 401/403 for authentication/authorization, 404 for unavailable resources, 409 for conflicts, 422 for validly structured but business-invalid input, 429 for throttling and 5xx for unexpected service failures. Use sanitized RFC 9457 Problem Details responses with a correlation ID and documented validation errors. Avoid leaking unauthorized resource existence.

#### 16.2.5 Example: leave request API without an initial form

Illustrative endpoint definition (not a native Elsa format):

```json
{
  "key": "create-leave-request",
  "application": "hr",
  "apiMajorVersion": 1,
  "method": "POST",
  "path": "/leave-requests",
  "target": {"type": "workflow", "key": "leave-approval", "entryPoint": "api-start"},
  "executionMode": "asynchronous",
  "authorization": {"authenticationRequired": true, "requiredScope": "hr.leave.create"},
  "requestSchema": {
    "type": "object",
    "additionalProperties": false,
    "required": ["employeeId", "startDate", "endDate", "reason"],
    "properties": {
      "employeeId": {"type": "integer", "minimum": 1},
      "startDate": {"type": "string", "format": "date"},
      "endDate": {"type": "string", "format": "date"},
      "reason": {"type": "string", "minLength": 1, "maxLength": 500}
    }
  },
  "inputMapping": {"employeeId": "body.employeeId", "actorId": "principal.subject"},
  "idempotencyRequired": true
}
```

The input mapping above is abbreviated; dates and reason are also mapped in the complete definition. The server checks that the caller can request leave for that employee, the date range is valid and the employee has enough leave balance. Identity comes from the authenticated principal, never from an untrusted body field.

```http
POST /api/runtime/hr/v1/leave-requests
Authorization: Bearer <access-token>
Idempotency-Key: leave-request-20261207-001
Content-Type: application/json
```

```json
{"employeeId": 123, "startDate": "2026-12-07", "endDate": "2026-12-09", "reason": "Annual leave"}
```

Illustrative response: `202 Accepted`, with `Location: /api/runtime/hr/v1/executions/ex_7821`.

```json
{
  "executionId": "ex_7821",
  "status": "Accepted",
  "statusUrl": "/api/runtime/hr/v1/executions/ex_7821"
}
```

```mermaid
flowchart LR
    A[API request] --> B[Validate identity, input and leave balance]
    B --> C[Create request and assign manager task]
    C --> D{Manager decision}
    D -->|Approve| E[Record approved leave]
    D -->|Reject| F[Record rejection]
    E --> G[Notify and update execution status]
    F --> G
```

The manager can use a generated Form.io approval form even though the initial request came through an API. Alternatively, an authorized external HR client can complete the task using the task API. For a fully automated read-only service, a published GET endpoint could query an approved employee leave-balance operation and return its mapped response synchronously, without any form or human task.

#### 16.2.6 API catalog, testing and documentation

Generate OpenAPI documents from active published definitions, including schemas, response codes, authentication requirements and examples. Serve an application-scoped Swagger UI or equivalent internal API catalog. Only show definitions permitted to the viewer; documentation visibility is not authorization. Support downloadable version-specific specifications for client generation and contract testing. Reserve status and management paths so application-defined routes cannot override them.

A test console supports selecting an endpoint draft, entering test parameters, validating requests and inspecting mapped outputs, status, duration and trace references. Test execution uses a separate environment, mocks or sandbox connectors by default. It must not silently invoke production write operations, send real notifications or approve real tasks. Production testing requires separate authorization and clearly identified side effects.

#### 16.2.7 Security and publication requirements

- Enforce API authentication and explicit scope/role grants independently of UI permissions. Use enterprise OIDC/OAuth2 access tokens for user and service callers; optionally support managed API credentials or mTLS under platform policy. No anonymous endpoints in the initial release.
- Resolve application scope from the registry and verify it against the principal. Enforce record/field policies, service-account grants, output filtering and approved operation access. Do not allow designer-defined security policy to weaken platform minimums.
- Limit requests by app, endpoint and caller; enforce payload/depth limits, execution quotas, timeout, pagination and rate limits. Apply webhook signature verification, timestamp/replay protection and event deduplication. Use approved outbound destinations for callbacks and protect against SSRF.
- Validate routes, schemas, target references, mappings, policy grants, version compatibility and execution mode before publishing. Require review of public-facing contracts and privilege changes.
- Publish endpoints atomically with the app release; invalidate registry/documentation caches. Support disabling or retiring an endpoint, rollback and a deprecation window. Breaking contract changes require a new major API version or explicitly managed migration; old major versions remain callable only when published and authorized.
- Pin endpoint and workflow dependencies for accepted executions. Unpublishing stops new calls; it does not automatically cancel already accepted executions. Emergency revocation may block new access immediately while existing processes are handled through audited operational controls.
- Record invocation ID, app and endpoint version, caller/service identity, status, duration, workflow correlation and authorization outcome. Redact tokens, secrets and sensitive business payloads. Provide metrics for request rate, errors, latency, throttling and workflow failures.

#### 16.2.8 Proposed additional management contracts

Routes below are relative to `/api/v1`; they are fixed administrative APIs, not generated business endpoints.

| Method and route | Purpose |
|---|---|
| `GET /applications/{appId}/endpoints` | List authorized endpoint definitions and lifecycle state |
| `POST /applications/{appId}/endpoints` | Create endpoint draft |
| `PUT /applications/{appId}/endpoints/{id}/draft` | Update route, schema, mapping and policy with revision check |
| `POST /applications/{appId}/endpoints/{id}/validate` | Validate draft and detect conflicts |
| `POST /applications/{appId}/endpoints/{id}/test` | Execute authorized sandbox test |
| `GET /applications/{appId}/endpoints/openapi` | Retrieve authorized published API specification |
| `GET /applications/{appId}/api-executions/{id}` | Inspect permitted invocation/execution history |

Endpoint activation/deactivation is performed through the shared release lifecycle, not by editing live route metadata directly. The generated runtime surface also provides reserved authorized execution-status routes and the existing task-completion API for hybrid workflows.

#### 16.2.9 Delivery boundary

Initial release: metadata dispatcher, authenticated GET/POST endpoints, typed request/response schemas, validation, approved query/workflow targets, synchronous bounded execution, durable asynchronous workflow starts, versioned publishing, OpenAPI export, audit and quotas. Extend to PUT/PATCH/DELETE, advanced schema composition, richer client testing, callbacks, webhooks and queue triggers after the core is proven. These are proposed implementation priorities; the Dynamic API Engine is custom platform work, not a complete built-in Elsa product feature.

## 17. Worked example: procurement application

### 17.1 Configuration

An app administrator creates the Procurement application, with pages for requests, approvals, vendor lookup and dashboards. Authorized users can start a purchase request and view their own submissions. Managers and finance staff receive tasks based on their role and organizational scope.

The illustrative rules are: justification required above EGP 10,000; director approval required above EGP 50,000; financial review before submission to the purchasing system. These are demonstration policies, not real organizational requirements.

```mermaid
flowchart TD
    S([Start]) --> R[Employee purchase request form]
    R --> M[Manager review form]
    M --> A{Manager decision}
    A -->|Return| R
    A -->|Reject| X[Notify rejection]
    A -->|Approve| C{Amount above EGP 50,000?}
    C -->|Yes| D[Director approval form]
    C -->|No| F[Finance review form]
    D --> B{Director decision}
    B -->|Approve| F
    B -->|Reject| X
    F --> Q{Finance decision}
    Q -->|Return| R
    Q -->|Reject| X
    Q -->|Approve| P[Approved purchasing API operation]
    P --> N[Notify requester]
    N --> E([Completed])
    X --> Z([Rejected])
```

| Step | Dynamic form / action | Assignment and rules |
|---|---|---|
| Employee request | Type, amount, description, vendor, files, justification | Requester; validate amount and conditional justification |
| Manager review | Original data read-only; decision and comments | Requester's manager; prevent unauthorized delegation |
| Director review | Request summary, budget context, decision | Director; only when threshold exceeded |
| Finance review | Budget code, validation result, comments, action | Finance group; verify budget through approved source |
| Purchase creation | No form; integration activity | Service credential with approved operation |
| Completion | Read-only summary and status | Requester and permitted reviewers |

### 17.2 Runtime walkthrough

1. An employee submits a software purchase request for EGP 65,000. The UI requires justification and the backend enforces it independently.
2. Elsa suspends the instance at manager review. The manager sees the request as read-only plus decision fields.
3. Approval routes to director review because the amount exceeds EGP 50,000.
4. After approval, finance verifies budget and submits its review. The workflow invokes a registered purchasing API using an idempotency key.
5. On success, the system stores the external reference, completes the request and sends a notification. On a transient failure, controlled retry occurs; uncertain external outcomes are reconciled before retrying a non-idempotent write.
6. The requester sees the authorized history and final status. Auditors can trace each decision back to the relevant workflow, form and rule versions.

## 18. Technology choices and licensing

| Layer | Proposed option | Notes |
|---|---|---|
| Frontend | Next.js, React, TypeScript | Unified studio and runtime |
| UI design | Tailwind CSS, shadcn/ui | Theme tokens; Form.io integration requires deliberate styling |
| Backend | .NET 10 | Modular backend, domain services and worker |
| Workflow | Elsa Workflows 3 family or supported successor | Verify selected version, human-task pattern and persistence |
| Workflow canvas | React Flow | Custom designer and Elsa translation layer |
| Form builder / renderer | Form.io frontend packages (`@formio/js`, `@formio/react`) | Embed without mandatory Form.io backend; review license and package compatibility |
| Rules | Typed custom DSL; optionally evaluate Microsoft RulesEngine | Prevent unrestricted expression execution |
| Data grids | TanStack Table or AG Grid | Validate free versus paid features and server-side design |
| Charts | Apache ECharts | Approved chart component wrappers |
| Page editor | Puck or custom builder | Restricted, schema-driven components |
| Database | PostgreSQL | App metadata, data, tasks, durable persistence |
| Cache | Redis (optional) | Add only when a measured need exists; review distribution license |
| Identity | Enterprise IdP / Keycloak | OIDC/SSO, app-scoped authorization |
| Real-time updates | SignalR (optional) | Task notifications and invalidation |
| Scheduled jobs | Elsa timers; Hangfire or Quartz.NET when needed | Avoid duplicate ownership of workflow scheduling |
| Files | Private S3-compatible storage | Choose on-premises implementation and check license |
| Deployment | Docker / approved container runtime | Internal registry and controlled releases |
| Observability | OpenTelemetry, Grafana-compatible tooling | Metrics, traces and logs; select compatible backend |

### 18.1 Build versus reuse

Reuse Elsa for durable workflow execution and Form.io for visual form design/rendering. Reuse established grid, chart and identity tools. Build the app studio/runtime, workflow graph translation, form policy bridge, app publishing model, safe query and integration gateways, authorization, audit, and unified task experience. These custom modules are the main product effort.

### 18.2 License and compatibility gates

Before approving the stack, pin exact versions and review their source licenses, transitive dependencies, enterprise-only components, distribution restrictions and support policies. Verify offline operation and local asset bundling. The design intentionally avoids making paid components mandatory, but zero total licensing cost is not guaranteed. Commercial support, identity infrastructure, deployment and operations also have costs.

## 19. Operations and deployment

### 19.1 On-premises topology

```mermaid
flowchart LR
    B[Internal users] --> RP[Reverse proxy / TLS]
    RP --> FE[Next.js studio and runtime]
    RP --> BE[.NET API]
    FE --> BE
    BE --> IDP[Enterprise identity provider]
    BE --> DB[(PostgreSQL)]
    BE --> FS[Private object storage]
    W[Background workers / Elsa] --> DB
    W --> FS
    BE --> GW[Integration gateway]
    W --> GW
    GW --> X[Approved internal systems]
    BE --> O[Monitoring]
    W --> O
```

Use internal DNS, TLS certificates, restricted egress, health checks, private package/container mirrors where required, and separate credentials for components. Bundle frontend styles, fonts and assets locally. Offline operation means no mandatory internet connection during normal runtime, not that network-dependent internal services remain available during network failure.

### 19.2 Reliability and support

Maintain automated database and object-storage backups, tested restore procedures, release rollback plans, infrastructure-as-code or repeatable configuration, and documented recovery runbooks. Monitor pending and overdue tasks, suspended workflows, outbox backlog, failed integrations, database saturation, worker errors and job durations. Provide an incident view that distinguishes transient failure, permanent error and uncertain external side effects.

When scaling workers horizontally, validate distributed locks or concurrency mechanisms required by the selected Elsa configuration. Run schema migrations with compatibility checks and a defined rollback or forward-fix strategy. Ensure retention jobs do not delete still-referenced versions or files.

## 20. Non-functional requirements

The targets below are proposed starting points for an internal deployment and require agreement on user count, dataset size, concurrency, hardware and availability needs.

| Area | Initial target / requirement |
|---|---|
| Availability | Target 99.9% monthly for production, subject to infrastructure and maintenance policy |
| Common API performance | p95 under 500 ms for ordinary authorized metadata/task reads at agreed test load |
| Forms | Interactive input and validation without noticeable lag for typical forms |
| Grids | p95 under 2 seconds for indexed, bounded first-page queries, excluding slow external services |
| Durability | Accepted task completion survives API/worker restarts |
| Backup | Proposed RPO 15 minutes and RTO 4 hours; validate feasibility and cost |
| Accessibility | Target WCAG 2.2 AA; test both directions and keyboard operation |
| Localization | Arabic/English, RTL/LTR, locale-aware dates and numeric formatting |
| Security | Deny-by-default authorization, secret protection, no unrestricted designer scripts |
| Maintainability | Modular contracts, automated tests, documented extension SDKs and migrations |
| Observability | Correlated logs, metrics and traces without secrets or sensitive payloads |
| Scalability | Scale workers and read workloads according to measured capacity |

Performance targets are not benchmarks and must be tested with representative forms, queries, connectors and concurrent workflow instances. Large exports and long-running workflows should use asynchronous jobs rather than long-lived HTTP requests.

## 21. Testing and acceptance

### 21.1 Proof-of-concept tests

- **POC-01:** Build a small visual workflow, translate/publish it into Elsa and execute it with conditional branches.
- **POC-02:** Pause for a human task, restart the server and resume successfully after a form submission.
- **POC-03:** Embed Form.io designer/renderer with locally served assets and no external internet dependency.
- **POC-04:** Apply custom branding and Arabic RTL layout to designer and runtime forms.
- **POC-05:** Demonstrate UI conditional visibility plus equivalent authoritative backend validation.
- **POC-06:** Create two applications and verify cross-app reads, writes and reference manipulation are rejected.
- **POC-07:** Publish a new form/workflow version while an old instance is active; both versions execute correctly.
- **POC-08:** Demonstrate a parameterized grid query, server-side pagination and an approved API lookup.
- **POC-09:** Submit a task twice and verify no duplicate transition or external side effect.
- **POC-10:** Demonstrate committee voting with three-of-five threshold and concurrent votes.
- **POC-11:** Publish a dynamic API route and invoke it without backend rebuild/restart; validate synchronous and asynchronous execution and OpenAPI output.
- **POC-12:** Verify route conflicts, unauthorized API calls, invalid payloads, duplicate idempotency keys, rollback and old execution version pinning across backend replicas.

### 21.2 Test strategy

Unit tests cover rules, schema validation, mappings, permission decisions, graph validation and state transitions. Integration tests use the actual selected Elsa persistence and PostgreSQL configuration, including retries and crash recovery. End-to-end browser tests cover app design, publication, navigation, task completion, Arabic layout, accessibility and exports. Security tests cover broken object authorization, field overposting, injection, SSRF, XSS, file uploads, unauthorized workflow resumption and malicious configuration imports. Load tests use realistic task counts, workflow instances and grid datasets. Restore and upgrade drills validate recovery and compatibility.

### 21.3 MVP acceptance criteria

| ID | Acceptance criterion |
|---|---|
| AC-01 | An authorized designer can create two separately scoped applications without new app-specific code. |
| AC-02 | Each app can contain multiple workflows with visually configured nodes and transitions. |
| AC-03 | A workflow can suspend for a human task, render its assigned form and resume after authorized completion. |
| AC-04 | Conditional fields and required values are enforced on the server, including when UI validation is bypassed. |
| AC-05 | A request can be returned, approved and rejected, with a recorded history. |
| AC-06 | A user cannot access another app's records or submit an unassigned task by changing IDs. |
| AC-07 | Publishing a new release does not alter a running instance's pinned definitions. |
| AC-08 | An approved API lookup and paged data grid work without exposing credentials. |
| AC-09 | Duplicate completion and worker restarts do not create duplicate accepted business actions. |
| AC-10 | Runtime and designer assets load within the intended on-premises network. |
| AC-11 | An administrator can inspect failures and perform an authorized, audited retry. |
| AC-12 | A basic app is usable in English and Arabic with appropriate layout direction. |
| AC-13 | Publish an authenticated API-only endpoint and a hybrid form/API workflow without application-specific code or backend restart. |
| AC-14 | Dynamic endpoints enforce schemas, caller scopes, app and record isolation, quotas and response filtering; publish/unpublish/rollback and generated OpenAPI reflect active versions. |
| AC-15 | A durable async API request returns an authorized execution status URL and retries do not create duplicate business actions. |

## 22. Implementation roadmap

This roadmap is dependency-based rather than a committed schedule. Build vertical slices early; do not spend months implementing every designer before validating a complete workflow.

| Phase | Scope | Exit checkpoint |
|---|---|---|
| 0 — Technical validation | Elsa graph/execution, Form.io embedding, runtime API routing, license review, security model, POC tests | Demonstrated end-to-end workflow with durable pause/resume |
| 1 — Foundation | Identity, application scope, PostgreSQL, app shell, audit baseline, CI/CD | Two isolated applications and secure basic access |
| 2 — Workflow/form vertical slice | Visual graph, form designer, versioned definitions, human task, inbox, basic conditions, basic API-triggered workflow | A complete approval process configured without new pages |
| 3 — Reliable MVP | Server-side validation, draft/publish, pinned versions, assignment, retry, history, secure API dispatcher and OpenAPI export | MVP acceptance criteria met for pilot scope |
| 4 — Data and integrations | API/SQL gateway, lookup fields, dynamic grids, filters, pagination, export, dynamic API schema editor and sandbox testing | Approved sources work securely across apps |
| 5 — Extended workflow | Parallel steps, polls, timers, escalation, sub-workflows, advanced rules | Tested complex business processes and incident recovery |
| 6 — Application experience | Page and dashboard builder, navigation, reusable templates, localization and themes | Business designers can assemble a complete app |
| 7 — Production hardening | Load/security testing, recovery, package promotion, documentation, operations | Pilot sign-off and controlled production deployment |

Security, versioning and reliable execution start in the first vertical slice; later phases extend and harden them rather than retrofit them. MVP should prioritize simple approvals, one form per human step, approved lookups, task inbox, isolation and release safety. Advanced dashboards, arbitrary layouts and complex integrations are not prerequisites to validate the core idea.

### 22.1 Indicative effort

Earlier discussion suggested roughly 1–2 weeks for a narrow proof of concept, 6–10 weeks for a functional MVP, 4–6 months for a production-ready initial platform and 9–18 months for a broader enterprise platform with two experienced full-time developers. These are preliminary planning ranges, not commitments or validated estimates. Integration complexity, security requirements, custom styling, framework limitations and testing can change the effort substantially. Re-estimate after Phase 0 and prioritize a pilot application.

## 23. Risks and open decisions

| Risk / decision | Mitigation or next action |
|---|---|
| Elsa translation and human-task integration are more complex than expected | Validate exact APIs, persistence and supported graph semantics in POC; use Elsa Studio if needed initially. |
| Form.io frontend validation differs from backend behavior | Define a supported subset, test parity and reject unsupported constructs on publish. |
| Arbitrary expressions introduce execution or injection risk | Use constrained typed rules and registered trusted functions. |
| Advanced components require commercial licenses | Review pinned package licenses; budget or choose alternatives before committing. |
| Cross-app or field-level information leaks | Enforce scoped policies across queries, forms, caches, exports and background tasks. |
| Running instances break when definitions change | Pin immutable releases and dependency versions; require explicit migration. |
| Duplicate or uncertain external writes | Durable outbox, deduplication, idempotent APIs and reconciliation. |
| The visual designer becomes too complex for business users | Restrict activity/component catalog, provide templates, clear validation and guided setup. |
| Generic JSON storage limits reporting performance | Typed projections and indexed relational metadata; define data ownership per app. |
| Runtime route collisions, stale caches or overly broad API permissions | Validate canonical route patterns, use authoritative release revisions and enforce independent endpoint/record policies. |
| Long-running workflow exposed as a synchronous API | Require bounded execution or durable async mode; test timeout and cancellation semantics. |
| Scope expands into a full general-purpose low-code competitor | Ship a focused pilot, validate actual use cases and expand only after feedback. |

### 23.1 Decisions requiring stakeholder approval

- Pilot application and first three representative workflows.
- Internal application isolation versus separate organization/tenant isolation.
- Existing identity provider, user directory and organizational hierarchy source.
- Approved SQL/API connector types, network policy and data governance.
- Elsa version, custom React Flow designer versus initial Elsa Studio usage.
- Dynamic API dispatcher versus native dynamic endpoint registration; API versioning, authentication, traffic quotas and external exposure policy.
- Form.io supported component subset, backend validation strategy and visual design approach.
- Rules DSL versus a suitably constrained existing engine.
- Grid library and any commercial licensing budget.
- Business record storage ownership and reporting model, including approval of the data-model-first architecture proposed in Section 15.4.
- Production infrastructure, availability targets, retention, backup and disaster recovery.
- Who may design, review, publish and administer integrations.
- MVP staffing, delivery milestones and maintenance ownership.

## 24. Definition of success

The project is successful when authorized staff can create and publish a new business application using the platform's existing component catalog, configure multiple workflows with optional forms, runtime-published REST APIs and conditional logic, assign and process tasks, integrate approved data sources, and manage permissions without a custom deployment for every app. Existing workflows remain stable after configuration changes, data stays isolated, and every business decision can be traced and audited.

Measure time to build a new workflow against the existing development process; designer task completion rate; percentage of business requests handled without custom code; task completion and failure rates; incident recovery time; and security/validation test pass rates. Establish numeric business targets after measuring the pilot baseline.

The recommended initial goal is not to reproduce every feature of Power Apps, Appian or Retool. It is to deliver a secure, reliable internal application factory that can grow through reusable modules and trusted developer extensions.

---

## Reference links for technical validation

These links identify proposed projects and documentation; exact release compatibility and licensing have not been independently verified for this specification.

- Elsa Workflows: <https://docs.elsaworkflows.io/> | <https://github.com/elsa-workflows/elsa-core>
- Form.io: <https://help.form.io/> | <https://github.com/formio/formio.js> | <https://github.com/formio/react>
- React Flow: <https://reactflow.dev/>
- Next.js: <https://nextjs.org/docs>
- .NET: <https://learn.microsoft.com/dotnet/>
- ASP.NET Core routing: <https://learn.microsoft.com/aspnet/core/fundamentals/routing>
- OpenAPI specification: <https://spec.openapis.org/oas/latest.html>
- JSON Schema: <https://json-schema.org/>
- HTTP Problem Details (RFC 9457): <https://www.rfc-editor.org/rfc/rfc9457>
- PostgreSQL: <https://www.postgresql.org/docs/>
- TanStack Table: <https://tanstack.com/table/latest>
- AG Grid: <https://www.ag-grid.com/>
- Apache ECharts: <https://echarts.apache.org/>
- Microsoft RulesEngine: <https://github.com/microsoft/RulesEngine>
- Puck: <https://puckeditor.com/>
- Keycloak: <https://www.keycloak.org/documentation>
- OpenTelemetry: <https://opentelemetry.io/docs/>

**End of specification.**
