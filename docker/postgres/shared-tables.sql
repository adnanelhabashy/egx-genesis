-- Shared tables (ADR-0005, issue #56): the platform tables all Applications share,
-- owned by the migration role, isolated by row-level security. Every runtime call
-- declares its Application (and for the Task Inbox, its user) with SET LOCAL inside a
-- transaction; the policies fail closed when a setting is missing.
-- Idempotent; applied by SharedTablesFixture and reused by provisioning later.

-- The migration role owns every table; runtime roles own nothing and keep NOBYPASSRLS.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_migrator') THEN
        CREATE ROLE egx_migrator NOLOGIN;
    END IF;
END $$;

-- Module schemas are owned by their module roles (#55). The migrator joins those
-- roles because PostgreSQL 19 accepts the schema CREATE ACL for CREATE TABLE but
-- requires schema *ownership* (direct or inherited) for CREATE INDEX.
GRANT egx_records, egx_workflows, egx_access TO egx_migrator;

SET ROLE egx_migrator;

CREATE TABLE IF NOT EXISTS records.business_records (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    data jsonb NOT NULL
);

CREATE TABLE IF NOT EXISTS workflows.human_tasks (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    assignee_id uuid
);

-- Minimal membership, just what the Task Inbox policy checks; #59 fleshes it out.
CREATE TABLE IF NOT EXISTS access.application_memberships (
    application_id uuid NOT NULL,
    user_id uuid NOT NULL,
    PRIMARY KEY (application_id, user_id)
);

RESET ROLE;

ALTER TABLE records.business_records ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.business_records FORCE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_tasks ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_tasks FORCE ROW LEVEL SECURITY;
ALTER TABLE access.application_memberships ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.application_memberships FORCE ROW LEVEL SECURITY;

-- Deny-when-missing isolation (ADR-0005). NULLIF guards the empty-string residue
-- SET LOCAL leaves on pooled sessions (docs/research/rls-isolation.md §3).
DROP POLICY IF EXISTS isolation ON records.business_records;
CREATE POLICY isolation ON records.business_records
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON workflows.human_tasks;
CREATE POLICY isolation ON workflows.human_tasks
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON access.application_memberships;
CREATE POLICY isolation ON access.application_memberships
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
           AND EXISTS (SELECT 1 FROM access.application_memberships m
                       WHERE m.application_id = human_tasks.application_id
                         AND m.user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid));

-- Lets the inbox policy's membership check see exactly the current user's own
-- memberships and nothing else; the check runs as the querying module role.
DROP POLICY IF EXISTS own_memberships ON access.application_memberships;
CREATE POLICY own_memberships ON access.application_memberships FOR SELECT
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid);

-- Each module reaches only its own tables. The one cross-schema grant (workflows
-- reading memberships) is confined to the current user's rows by own_memberships.
GRANT SELECT, INSERT, UPDATE, DELETE ON records.business_records TO egx_records;
GRANT SELECT, INSERT, UPDATE, DELETE ON workflows.human_tasks TO egx_workflows;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.application_memberships TO egx_access;
GRANT SELECT ON access.application_memberships TO egx_workflows;
