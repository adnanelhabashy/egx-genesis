-- Shared tables (ADR-0005, issue #56): the platform tables all Applications share,
-- owned by the migration role, isolated by row-level security. Every runtime call
-- declares its Application (and for the Task Inbox, its user) with SET LOCAL inside a
-- transaction; the policies fail closed when a setting is missing.
-- Idempotent; applied by SharedTablesFixture and reused by provisioning later.

-- Module schemas are owned by their module roles (#55). The migrator joins those
-- roles because PostgreSQL 19 accepts the schema CREATE ACL for CREATE TABLE but
-- requires schema *ownership* (direct or inherited) for CREATE INDEX.
GRANT egx_records, egx_workflows, egx_access, egx_applications TO egx_migrator;

SET ROLE egx_migrator;

-- Business Records carry their Entity and the Data Model Version they were validated
-- against (ADR-0009, issue #63). The defaults only serve rows that predate the columns.
CREATE TABLE IF NOT EXISTS records.business_records (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    data jsonb NOT NULL
);
ALTER TABLE records.business_records ADD COLUMN IF NOT EXISTS entity text NOT NULL DEFAULT '';
ALTER TABLE records.business_records ADD COLUMN IF NOT EXISTS data_model_version integer NOT NULL DEFAULT 0;

-- Data Model Versions (ADR-0009, issue #63): Publishing an Entity appends the next
-- immutable Version of its definition; existing Versions are never rewritten, so Records
-- pinned to them stay valid. Immutability is grant-level, like Releases (ADR-0006).
CREATE TABLE IF NOT EXISTS records.data_model_versions (
    application_id uuid NOT NULL,
    entity text NOT NULL,
    version integer NOT NULL,
    definition jsonb NOT NULL,
    published_by uuid NOT NULL,
    published_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, entity, version)
);

-- Human Tasks (ADR-0013): Assignment is stored resolved at creation (ADR-0016): either a
-- user (assignee_id) or an Application Role (assignment_role, a Task Queue), plus the rule
-- that produced it ('user', 'role', later 'requesters-manager' — issue #166). A queue task
-- starts Queued and a role holder claims it (Claimed); a named task starts Pending.
CREATE TABLE IF NOT EXISTS workflows.human_tasks (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    assignee_id uuid
);
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS name text NOT NULL DEFAULT '';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS state text NOT NULL DEFAULT 'Pending';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS revision integer NOT NULL DEFAULT 1;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS outcome text;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS completed_by uuid;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS completed_at timestamptz;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS workflow_instance_id text NOT NULL DEFAULT '';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS activity_instance_id text NOT NULL DEFAULT '';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS activity_id text NOT NULL DEFAULT '';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS assignment_role text;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS assignment_rule text NOT NULL DEFAULT 'user';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS claimed_by uuid;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS claimed_at timestamptz;
-- Distinct-Actor Rule (ADR-0049, issue #68): the actors who completed the earlier steps
-- this task is distinct from, resolved from the same Workflow Instance when the task is
-- created (ADR-0016's resolve-at-creation rule). A UUID array keeps the snapshot on the
-- task so later changes to history or grants cannot weaken the rule. escalation_role is
-- the Application Role that receives a task the rule strands (ADR-0034).
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS excluded_actor_ids uuid[] NOT NULL DEFAULT '{}';
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS escalation_role text;
CREATE UNIQUE INDEX IF NOT EXISTS human_tasks_application_id_id ON workflows.human_tasks (application_id, id);
-- #67: a crash between saving this row and Elsa saving its bookmark replays the Activity.
-- One open task per Workflow Instance and Activity makes that replay a no-op; the completed
-- task leaves the index so a later visit to the same Activity still creates a new task.
-- Escalated is open for this purpose too: the replay must find the stranded task (#68).
-- The predicate changed with #68, so replace the old index once; afterwards this is a no-op.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_indexes
        WHERE schemaname = 'workflows' AND indexname = 'human_tasks_open_activity'
          AND indexdef LIKE '%Escalated%')
    THEN
        DROP INDEX IF EXISTS workflows.human_tasks_open_activity;
        CREATE UNIQUE INDEX human_tasks_open_activity
            ON workflows.human_tasks (application_id, workflow_instance_id, activity_id)
            WHERE state IN ('Pending', 'Queued', 'Claimed', 'Escalated');
    END IF;
END $$;

-- Append-only Human Task history (ADR-0016 reassignment, ADR-0023 pattern): claim, release,
-- reassignment and every outcome are kept. The runtime role may only SELECT and INSERT.
CREATE TABLE IF NOT EXISTS workflows.human_task_events (
    seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    event text NOT NULL,
    actor_id uuid,
    outcome text,
    from_assignee_id uuid,
    to_assignee_id uuid,
    from_role text,
    to_role text,
    from_rule text,
    to_rule text,
    occurred_at timestamptz NOT NULL DEFAULT now(),
    FOREIGN KEY (application_id, human_task_id)
        REFERENCES workflows.human_tasks (application_id, id)
);

CREATE TABLE IF NOT EXISTS workflows.resume_outbox (
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    outcome text NOT NULL,
    state text NOT NULL DEFAULT 'Pending',
    failed_attempts integer NOT NULL DEFAULT 0,
    PRIMARY KEY (application_id, human_task_id),
    FOREIGN KEY (application_id, human_task_id)
        REFERENCES workflows.human_tasks (application_id, id)
);
-- A host claims a batch (Pending -> Claimed) and commits before resuming; a dead host's
-- claim is reclaimed after a staleness bound (#67).
ALTER TABLE workflows.resume_outbox ADD COLUMN IF NOT EXISTS claimed_at timestamptz;

-- Membership (GLOSSARY): admission to one Application, prerequisite for any role or
-- Human Task. creator/reviewer are the per-Application design-time roles (ADR-0015).
CREATE TABLE IF NOT EXISTS access.application_memberships (
    application_id uuid NOT NULL,
    user_id uuid NOT NULL,
    creator boolean NOT NULL DEFAULT false,
    reviewer boolean NOT NULL DEFAULT false,
    PRIMARY KEY (application_id, user_id)
);
ALTER TABLE access.application_memberships ADD COLUMN IF NOT EXISTS creator boolean NOT NULL DEFAULT false;
ALTER TABLE access.application_memberships ADD COLUMN IF NOT EXISTS reviewer boolean NOT NULL DEFAULT false;

-- Application Roles and their permissions (ADR-0016, ADR-0047, issue #60): roles are
-- defined per Application and granted to directory groups or users; Access evaluates
-- action, Entity and field permissions from these tables, denying by default. The
-- composite keys keep application_id in every reference (rls-isolation.md §4, R8).
-- field '' marks an entity-level permission; entity-level and field-level grants are
-- distinct, so an entity-level read never opens a field (the ADR-0047 example).
CREATE TABLE IF NOT EXISTS access.application_roles (
    application_id uuid NOT NULL,
    role_name text NOT NULL,
    PRIMARY KEY (application_id, role_name)
);

CREATE TABLE IF NOT EXISTS access.role_grants (
    application_id uuid NOT NULL,
    role_name text NOT NULL,
    grantee_type text NOT NULL CHECK (grantee_type IN ('user', 'group')),
    grantee text NOT NULL,
    PRIMARY KEY (application_id, role_name, grantee_type, grantee),
    FOREIGN KEY (application_id, role_name)
        REFERENCES access.application_roles (application_id, role_name)
);

CREATE TABLE IF NOT EXISTS access.role_permissions (
    application_id uuid NOT NULL,
    role_name text NOT NULL,
    action text NOT NULL,
    entity text NOT NULL,
    field text NOT NULL DEFAULT '',
    PRIMARY KEY (application_id, role_name, action, entity, field),
    FOREIGN KEY (application_id, role_name)
        REFERENCES access.application_roles (application_id, role_name)
);

-- The Application registry (ADR-0020, issue #59): slug -> Application, consulted by the
-- host middleware before any Application scope exists, so it cannot sit behind an
-- application_id policy. It is a platform catalog, not Application data: isolation is by
-- grants (only egx_applications reaches it), guarded by ApplicationsAdminTests.
-- active_release points at the active Release (ADR-0006); the module moves it in the same
-- transaction that inserts the Release, which is what makes activation atomic.
CREATE TABLE IF NOT EXISTS applications.applications (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    slug text NOT NULL UNIQUE,
    name text NOT NULL
);
ALTER TABLE applications.applications ADD COLUMN IF NOT EXISTS active_release integer;
-- Bumped by every Publish and Rollback (#152): hosts keep the highest-sequence activation they
-- have seen, so a refresh that arrives late can never overwrite a newer one.
ALTER TABLE applications.applications ADD COLUMN IF NOT EXISTS activation_seq bigint NOT NULL DEFAULT 0;

-- Drafts and Releases (ADR-0006, issue #61): a Draft is the editable, unpublished state of
-- an Application's Definitions (skeleton: one per Application); a Release is an immutable
-- manifest pinning exact Versions. Unlike the registry these are ordinary Application data,
-- so they sit behind the same RLS isolation as every other shared table. Releases are never
-- updated or deleted — the grants below withhold those rights, so even a module bug cannot
-- rewrite a published Release. No FK from active_release to releases: TRUNCATE-based test
-- resets must not cascade into the registry, and the module maintains the pointer.
CREATE TABLE IF NOT EXISTS applications.drafts (
    application_id uuid PRIMARY KEY,
    content text NOT NULL,
    updated_by uuid NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS applications.releases (
    application_id uuid NOT NULL,
    release_no integer NOT NULL,
    manifest jsonb NOT NULL,
    published_by uuid NOT NULL,
    published_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, release_no)
);

RESET ROLE;

ALTER TABLE records.business_records ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.business_records FORCE ROW LEVEL SECURITY;
ALTER TABLE records.data_model_versions ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.data_model_versions FORCE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_tasks ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_tasks FORCE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_task_events ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_task_events FORCE ROW LEVEL SECURITY;
ALTER TABLE workflows.resume_outbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.resume_outbox FORCE ROW LEVEL SECURITY;
ALTER TABLE access.application_memberships ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.application_memberships FORCE ROW LEVEL SECURITY;
ALTER TABLE access.application_roles ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.application_roles FORCE ROW LEVEL SECURITY;
ALTER TABLE access.role_grants ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.role_grants FORCE ROW LEVEL SECURITY;
ALTER TABLE access.role_permissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.role_permissions FORCE ROW LEVEL SECURITY;
ALTER TABLE applications.drafts ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.drafts FORCE ROW LEVEL SECURITY;
ALTER TABLE applications.releases ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.releases FORCE ROW LEVEL SECURITY;

-- Deny-when-missing isolation (ADR-0005). NULLIF guards the empty-string residue
-- SET LOCAL leaves on pooled sessions (docs/research/rls-isolation.md §3).
DROP POLICY IF EXISTS isolation ON records.business_records;
CREATE POLICY isolation ON records.business_records
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON records.data_model_versions;
CREATE POLICY isolation ON records.data_model_versions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON workflows.human_tasks;
CREATE POLICY isolation ON workflows.human_tasks
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON workflows.human_task_events;
CREATE POLICY isolation ON workflows.human_task_events
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON workflows.resume_outbox;
CREATE POLICY isolation ON workflows.resume_outbox
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON access.application_memberships;
CREATE POLICY isolation ON access.application_memberships
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON access.application_roles;
CREATE POLICY isolation ON access.application_roles
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON access.role_grants;
CREATE POLICY isolation ON access.role_grants
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON access.role_permissions;
CREATE POLICY isolation ON access.role_permissions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON applications.drafts;
CREATE POLICY isolation ON applications.drafts
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON applications.releases;
CREATE POLICY isolation ON applications.releases
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The cross-application Task Inbox (ADR-0012) runs under its own deliberate, named,
-- SELECT-only policy: a task is visible without an Application scope only to its
-- current assignee, and only while they are a member of the task's Application.
-- Policies are permissive (OR'd), so both cross-application policies apply only when no
-- Application is declared; otherwise an App A call would also see the user's App B rows.
DROP POLICY IF EXISTS task_inbox ON workflows.human_tasks;
CREATE POLICY task_inbox ON workflows.human_tasks FOR SELECT
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND assignee_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid
           AND NOT ((SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid
                    = ANY(excluded_actor_ids))
           AND EXISTS (SELECT 1 FROM access.application_memberships m
                       WHERE m.application_id = human_tasks.application_id
                         AND m.user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid));

-- Lets the inbox policy's membership check see exactly the current user's own
-- memberships and nothing else; the check runs as the querying module role.
-- Only the resume processor sets this named worker scope; it can find pending requests and
-- acknowledge them across Applications, but cannot create tasks or resume requests.
DROP POLICY IF EXISTS resume_worker ON workflows.human_tasks;
CREATE POLICY resume_worker ON workflows.human_tasks FOR SELECT
    USING (current_setting('app.resume_worker', true) = 'on');
DROP POLICY IF EXISTS resume_worker_select ON workflows.resume_outbox;
CREATE POLICY resume_worker_select ON workflows.resume_outbox FOR SELECT
    USING (current_setting('app.resume_worker', true) = 'on');
DROP POLICY IF EXISTS resume_worker_update ON workflows.resume_outbox;
CREATE POLICY resume_worker_update ON workflows.resume_outbox FOR UPDATE
    USING (current_setting('app.resume_worker', true) = 'on')
    WITH CHECK (current_setting('app.resume_worker', true) = 'on');

DROP POLICY IF EXISTS own_memberships ON access.application_memberships;
CREATE POLICY own_memberships ON access.application_memberships FOR SELECT
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid);

-- Each module reaches only its own tables. The one cross-schema grant (workflows
-- reading memberships) is confined to the current user's rows by own_memberships.
GRANT SELECT, INSERT, UPDATE, DELETE ON records.business_records TO egx_records;
-- Immutable Data Model Versions (ADR-0009): SELECT and INSERT only, never UPDATE or DELETE.
GRANT SELECT, INSERT ON records.data_model_versions TO egx_records;
GRANT SELECT, INSERT, UPDATE, DELETE ON workflows.human_tasks TO egx_workflows;
-- History is append-only like the audit: no UPDATE or DELETE grant.
GRANT SELECT, INSERT ON workflows.human_task_events TO egx_workflows;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA workflows TO egx_workflows;
GRANT SELECT, INSERT, UPDATE, DELETE ON workflows.resume_outbox TO egx_workflows;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.application_memberships TO egx_access;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.application_roles TO egx_access;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.role_grants TO egx_access;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.role_permissions TO egx_access;
-- Workflows owns Assignment, Task Queues and Claim (ADR-0001, ADR-0013): it reads the
-- Membership (prerequisite) and Application Role grants it authorizes against, always under
-- the Application and user scopes its policies require.
GRANT USAGE ON SCHEMA access TO egx_workflows;
GRANT SELECT ON access.application_memberships, access.application_roles, access.role_grants TO egx_workflows;
GRANT SELECT, INSERT, UPDATE ON applications.applications TO egx_applications;
GRANT SELECT, INSERT, UPDATE, DELETE ON applications.drafts TO egx_applications;
-- Immutable Releases (ADR-0006): SELECT and INSERT only, never UPDATE or DELETE.
GRANT SELECT, INSERT ON applications.releases TO egx_applications;
