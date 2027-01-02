# EGX Genesis

A self-hosted application factory for the Egyptian Exchange: EGX developers build and publish business Applications from metadata, which a shared runtime executes for EGX staff and Partners.

## Language

### Platform structure

**EGX Genesis**:
The product: the shared platform that hosts, designs, publishes and runs Applications.
_Avoid_: EGX Forge, Enterprise Low-Code Platform, the factory

**Application**:
An independently scoped business system built on the platform (e.g. Procurement, HR), owning its own Definitions, roles and data.
_Avoid_: App (in formal text), tenant, project, module

**Archived Application**:
An Application made read-only by an Admin; no new starts or edits, running instances finish, the slug stays reserved.
_Avoid_: deleted, disabled, retired

**External Application**:
An Application whose Runtime is published to the internet for Partner Users.
_Avoid_: Public app, portal (as a type)

**Membership**:
A user's or group's admission to one Application, a prerequisite for any role or Human Task in it.
_Avoid_: Access, enrollment

**Application Role**:
A business role defined inside one Application (e.g. Procurement Approver), granted to directory groups or users.
_Avoid_: Group (that's the directory's), permission

**Definition**:
A designed, app-owned artifact with a stable key: a Workflow, Form, Page, Grid, Dashboard, Report, Reporting View, Rule, Data Model or Endpoint.
_Avoid_: Config, metadata object

**Draft**:
The editable, unpublished state of a Definition.

**Version**:
An immutable snapshot of a Definition, created on publication.
_Avoid_: Revision (reserved for optimistic-concurrency counters)

**Release**:
An immutable manifest pinning exact Versions of all of an Application's Definitions; exactly one Release per Application is active.
_Avoid_: Deployment, build

**Publish**:
To validate and atomically activate a new Release.
_Avoid_: Deploy, go live

**Rollback**:
Making an earlier Release active again for new work; it never reverts completed actions or existing Workflow Instances.

**Application Package**:
An exported, credential-free bundle of an Application's Definitions and manifest, used to promote between environments.

**Plugin**:
A packaged extension of EGX Genesis, delivered as a Content Plugin or a Code Plugin and enabled per Application.
_Avoid_: extension, add-on, app store

**Content Plugin**:
A Plugin that contains Definitions only (Forms, Workflows, Pages, Grids, Dashboards, Reports, Rules, Data Models, Endpoints, Themes, Layout Templates, Menus), installed from an Application Package (#108) and activated by a Release (#165).
_Avoid_: template, template pack, shared template, starter app

**Code Plugin**:
A Plugin that contains compiled .NET code built into the platform image by CI (#163), contributes only to the four extension points in ADR-0056, and is enabled per Application (#164).
_Avoid_: binary plugin, extension module, runtime upload

**Plugin Manifest**:
The static JSON file in a Code Plugin package that declares `id`, `version`, `licence`, `minimumPlatformVersion` and `contributions`; it contains no secrets.
_Avoid_: plugin config, descriptor, manifest.json (in prose)

### Process

**Workflow**:
A Definition describing a business process as a graph of Activities and transitions.
_Avoid_: Flow, process definition, pipeline

**Workflow Instance**:
One execution of a Workflow, pinned to the Release and Versions it started with.
_Avoid_: Case, run, process

**Activity**:
A node in a Workflow graph (e.g. Human Task, Run Data Operation, Evaluate Rule, Timer).
_Avoid_: Step (use for user-facing stage names only), block, node (in prose)

**Entry Point**:
A configured way to start or resume a Workflow: Form, Endpoint or schedule (webhooks and messages are Future).
_Avoid_: Trigger (unqualified)

**Human Task**:
A durable unit of work assigned to people, on which a Workflow Instance waits.
_Avoid_: Job, ticket, work item

**Cancelled Human Task**:
A Human Task closed by an instance cancel, with one event and one audit row naming the reason; it can no longer be claimed or completed.
_Avoid_: closed, withdrawn (withdrawal is the requester's pre-Submission action)

**Assignment**:
The binding of a Human Task to a user, group or rule-resolved set of users.

**Task Queue**:
Human Tasks assigned to an Application Role rather than a person; any holder of the role may claim one.
_Avoid_: Pool, group task

**Return**:
An outcome that sends work back to an earlier step for correction, as opposed to Reject, which ends it.
_Avoid_: Send back, reopen

**Outcome Comment**:
The text a person gives when completing a Human Task with an outcome; a step can require it for chosen outcomes (usually Return and Reject). It is kept in the task history and shown to the next person and on the record page.
_Avoid_: Note (that is a Data Model field), remark

**Due Time**:
The optional moment by which a Human Task should be completed; drives Reminders and Escalation.
_Avoid_: SLA (for the single value), deadline (reserved for regulatory deadlines)

**Reminder**:
An optional email and in-app notice sent at a configured offset before or after a Due Time.

**Escalation**:
Notifying a chosen Application Role when a Human Task is overdue, so it can be reassigned. The Distinct-Actor Rule also uses this role when it leaves nobody eligible, without waiting for a Due Time.
_Avoid_: Auto-reassign

**Delegation**:
A person's date-ranged hand-over of their newly assigned named Human Tasks to a colleague holding the same Application Role.
_Avoid_: Proxy, substitute

**Distinct-Actor Rule**:
A per-step setting (ADR-0049) requiring the person acting on a Human Task to differ from the person who acted on named earlier steps (e.g. EGX Examiner L2 must not be L1). A runtime check; unrelated to Publishing, which has no four-eyes rule.
_Avoid_: Four-eyes (that's the rejected design-time rule)

**Step Field Access**:
The per-field Read, Write or Hidden setting a Creator configures on a Human Task step (ADR-0058). It is snapshotted on the task at creation and only narrows the Application Role's field permissions, never widens them; a Hidden field never reaches that step's actor.
_Avoid_: field permission (that is the Application Role's grant), conditional visibility rule

**Submission Point**:
A Workflow step marked so that completing it freezes a numbered Form Submission and issues a Submission Receipt.

**Task Inbox**:
The unified, cross-Application list of a user's Human Tasks on the platform domain; Partner Users use the Task Inbox inside their External Application.

**Poll**:
A committee Activity collecting independent Votes against a quorum and threshold (Future).
_Avoid_: Using "poll" for periodic data reloading (that's a Refresh)

**Vote**:
One eligible voter's audited decision in a Poll.

**Refresh**:
Periodic or event-driven reloading of grid or dashboard data.
_Avoid_: Polling

**Outage Notice**:
An audited record, made by an Admin, that EGX Genesis was unavailable for a period; deadlines inside it are formally extended.
_Avoid_: Downtime log, incident (that's an execution failure)

**Incident**:
A failed or uncertain Activity execution needing visibility and controlled operator action.
_Avoid_: Error, failure (as nouns for the tracked thing)

**Dependency register**:
The living list in `docs/dependency-register.md` of every dependency with its pinned version or digest, licence and source mirror, as required by ADR-0050. A dependency is added to the register before it is added to the code.
_Avoid_: BOM (a dependency register is not an SBOM; SBOMs are generated per build with Syft)

### Design and runtime surfaces

**Studio**:
The EGX Genesis design screens (Form builder, Data Model designer, Rule editor, Page builder), in dev and test only.
_Avoid_: IDE, designer (unqualified)

**Elsa Studio**:
Elsa's own Workflow designer, used by Creators in dev and test; it saves Drafts only.

**Runtime**:
The screens and APIs Business Users and Partner Users work in: Forms, Pages, Grids, Dashboards, Task Inbox and Endpoints.

**Form**:
A Definition describing a data entry/view screen, rendered from a Form.io-compatible schema.

**Form Submission**:
An immutable snapshot of data submitted through a Form Version.

**Submission Receipt**:
Proof given to a submitter of a Form Submission at a submission point: reference, Submission number, server UTC time and content hash.
_Avoid_: Acknowledgement, confirmation

**Rule**:
A Definition of a typed condition and action for Form behaviour (visibility, conditional required, calculation) and record validation, evaluated identically in browser and server. Workflow routing uses Elsa expressions instead.
_Avoid_: Script, expression (for the whole rule)

**Page**:
A Definition laying out registered Components into a screen of an Application.

**Component**:
A developer-registered UI building block with a schema, designer controls, renderer and server-side contract.
_Avoid_: Widget (except "custom business widget"), plugin

**Theme**:
An Application's visual identity expressed as platform-checked tokens (logo, colours, font, radius, density, mode).
_Avoid_: Skin, stylesheet, branding (as a noun for the settings)

**Layout Template**:
A platform-provided overall page structure (e.g. sidebar, top bar, portal) an Application chooses.
_Avoid_: Master page, shell (unqualified)

**Grid**:
A Definition presenting an Entity's Business Records, queried through `Records`, as a paged, filterable table.
_Avoid_: Table (in prose), list view

**Reporting View**:
A read-only, flat view of an Application's Business Records for one Application Role, containing only fields that role may read; the only source reports may query.
_Avoid_: Report table, raw view

**Report**:
A Definition of a formatted, printable report (Telerik Reporting) built on Reporting Views.

**Dashboard**:
A Definition composed of KPI, chart and Grid Components with user-aware filtering.

**Endpoint**:
A runtime REST route published by an Application, dispatched to a Workflow (start or Human Task action) or to Business Records through `Records`.
_Avoid_: Dynamic API (for a single route), web service

**Step Endpoint**:
An Endpoint, enabled per Workflow start or step action, that performs that action exactly as its Form would.
_Avoid_: Task API, action API

**Personal API Token**:
A time-limited, revocable credential a person creates after an MFA login so a system can call Endpoints as them.
_Avoid_: API key, service token

**Service Identity**:
A Keycloak account for an internal EGX system or a call between Applications; never acts on Human Tasks and never given to Partners.
_Avoid_: Service account (in prose), bot, system user

**Execution**:
A durable record of an accepted asynchronous Endpoint request, its state and its outcome, readable through a status URL.

### Data and integration

**Data Model**:
A Definition of business Entities, fields and relationships, stored in either Storage Mode.
_Avoid_: Schema (unqualified), form table

**Detail List**:
A field of type `list` that holds the lines of a master-detail Business Record (invoice lines, request items), each line typed by the list's own sub-fields; the lines are stored inside the header record and saved with it (ADR-0057).
_Avoid_: Child table, sub-form, repeater

**Detail Row**:
One line of a Detail List, named across edits by its server-generated `_rowId`.
_Avoid_: Child record (that is a separate Entity with a Reference)

**Data Grid**:
The Form component that edits a Detail List as a table: add, edit and remove rows (Form.io `datagrid`, ADR-0057).
_Avoid_: Grid (that is the Runtime list of records), editgrid

**Entity**:
A business concept within a Data Model (e.g. PurchaseRequest).

**Localised Text**:
A Data Model field type holding an Arabic and an English value, with a per-field rule for which languages are required.
_Avoid_: Translated field, bilingual string

**Storage Mode**:
How an Entity's Business Records are stored: **Record Store** (flexible, versioned payload) or **Managed Table** (generated typed table).

**Partner Owner**:
The Partner a Business Record belongs to; Partner callers only ever see records they own.

**Retired Field**:
A Data Model field hidden from Creators but whose data is kept for older Releases and running Workflow Instances.
_Avoid_: Deleted field, deprecated field

**Business Record**:
A stored instance of an Entity, shared across all Forms, Workflow steps and Endpoints that use it.
_Avoid_: Submission (that's the Form Submission snapshot)

**Attachment**:
A file attached to a Business Record or Human Task, openable only after it passes scanning; its Clean bytes are stored as a Mayan Document behind Genesis.
_Avoid_: Document (too broad), upload

**Mayan EDMS**:
The self-hosted, GPL-2.0 document management system (pinned 4.12.2) that holds Clean Attachment files in its own SeaweedFS bucket and provides OCR, search, previews, versions, metadata, tags, retention fields and GPG file signatures behind Genesis.
_Avoid_: DMS (unqualified), document store (general)

**Mayan Document**:
The Mayan EDMS document holding one Attachment's file and its versions. It is never the authorization point for a Business Record; Genesis decides access.
_Avoid_: Document (unqualified), file

**Document Store**:
Mayan EDMS together with its dedicated SeaweedFS bucket `mayan`: the storage backend for Attachments.
_Avoid_: bucket, attachment store

**Mayan File Signature**:
A GPG detached or embedded signature Mayan records over a document file, with its verification state. Distinct from a Signature Step.
_Avoid_: e-signature, digital signature (unqualified), signature

**Data Source**:
A registered connection to an approved external system (database, API, queue).
_Avoid_: Connection string, integration (as a noun for the connection)

**Data Operation**:
A specific approved query, command or API call on a Data Source, with typed inputs and outputs.
_Avoid_: Query (unqualified), raw SQL

**Lookup**:
A read-only Data Operation that supplies the options of a Form field, with a stored key and a displayed label.
_Avoid_: dropdown source, data source (that's the Admin-registered connection)

**Dependent Lookup**:
A Lookup whose options are filtered by one or more parent Form values, passed as typed inputs; a parent change clears invalid children.
_Avoid_: cascading dropdown (in formal text)

**Connector**:
The developer-built adapter type that Data Sources are created from: REST, Oracle, SQL Server, PostgreSQL and SMTP in the MVP, or a connector Code Plugin enabled for the Application.

**Secret Reference**:
A pointer to a credential held in the secret store; the only form in which credentials appear in Definitions.

### Signature and email approval

**Internal Approval Signature**:
The signature produced by a Signature Step: a recorded internal approval, not a qualified or accredited certificate signature, and not asserted to have the legal weight of a handwritten signature (open for EGX Legal).
_Avoid_: qualified signature, electronic signature (unqualified)

**Signature Step**:
A Human Task step configured to require an e-signature before its Approve outcome: the approver draws a signature or applies a Saved Signature Image.
_Avoid_: signing step, sign-off

**Signed Copy**:
The new PDF produced by a Signature Step and stored as a new Mayan version or file; the original file is unchanged.
_Avoid_: signed document (unqualified), replacement

**Saved Signature Image**:
An approver's owner-only, encrypted reusable drawing or image, applied only by that approver at an authorized Signature Step.
_Avoid_: signature (unqualified), stamp

**Signature Record**:
The tamper-evident audit entry for a signature: signer, UTC time, method, task, and the SHA-256 hashes of the original and the Signed Copy.
_Avoid_: signature log, audit log (general)

**Email Approval**:
A link-only email inviting a named approver to review and sign a Human Task from a TOTP-gated confirm page; the email carries no business content, no document and no code.
_Avoid_: email signature, email voting

**Approval Token**:
The single-use, expiring bearer secret in an Email Approval link, stored only as a hash and bound to the task, the approver and the document hash.
_Avoid_: link, code, password

**Approver TOTP**:
The authenticator-app one-time code that an approver enrolled in advance, required in Email Approval before the document is shown.
_Avoid_: emailed code, one-time code (unqualified), OTP

## People

**Partner**:
An outside organisation (listed company, member firm, broker, regulator) whose users or systems use EGX Genesis.
_Avoid_: External client, customer, tenant

**Partner Administrator**:
A Partner's nominated user who manages that Partner's own users and their Application Roles, and confirms the list every 90 days.
_Avoid_: Company admin, Admin (that's the platform-wide role)

**Partner User**:
A person working for a Partner who uses an External Application's Runtime.
_Avoid_: External user, client user

**Creator**:
An EGX developer who builds and edits Drafts of Definitions in the Applications they are granted; cannot Publish. Not the Business User who creates a request at runtime.
_Avoid_: Designer, developer, citizen developer

**Reviewer**:
Reviews a Creator's Drafts in the Applications they are granted, then Publishes them or returns them for changes.
_Avoid_: Publisher, approver (reserved for runtime Approvals)

**Admin**:
The only platform-wide role: can do everything in every Application, including Publishing their own changes and managing users, Data Sources and credentials. Sees Business Records only through an Application Role.
_Avoid_: Superuser, root, Platform Administrator, Application Administrator, Integration Administrator

**Business User**:
Starts requests, submits Forms and completes assigned Human Tasks.
_Avoid_: End user, customer

**Platform Developer**:
Writes platform code: engines, Connectors, Components and custom Activities.

### Disclosure pilot

These are Application Roles and concepts of the pilot Disclosure Application, not platform roles.

**Disclosure**:
A statement a Listed Company submits to EGX for examination.
_Avoid_: Filing, report, submission (that's the Form Submission)

**Listed Company**:
A Partner whose securities are listed on EGX and who submits Disclosures.
_Avoid_: Client, issuer (unless the business adopts it)

**Preparer**:
The Listed Company's Partner User who enters a Disclosure.
_Avoid_: Entry user, maker

**Company Approver**:
The Listed Company's Partner User who checks a Disclosure before it is sent to EGX.
_Avoid_: Company reviewer, checker

**EGX Examiner**:
An EGX Business User who examines a Disclosure after the Company Approver sends it.
_Avoid_: EGX reviewer (Reviewer is the design-time role)
