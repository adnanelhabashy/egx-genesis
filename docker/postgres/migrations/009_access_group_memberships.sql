-- Group Membership and role materialisation (ADR-0015, issue #174): a group's admission to
-- one Application is explicit, like a user's, and is the prerequisite for its members' role
-- grants and Human Tasks. cross_partner prepares Partner scoping (#77).
-- Idempotent; applied by the versioned migration runner (issue #221).

CREATE TABLE IF NOT EXISTS access.group_memberships (
    application_id uuid NOT NULL,
    group_name     text NOT NULL,
    creator        boolean NOT NULL DEFAULT false,
    reviewer       boolean NOT NULL DEFAULT false,
    PRIMARY KEY (application_id, group_name)
);

ALTER TABLE access.application_roles ADD COLUMN IF NOT EXISTS cross_partner boolean NOT NULL DEFAULT false;

ALTER TABLE access.group_memberships ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.group_memberships FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON access.group_memberships;
CREATE POLICY isolation ON access.group_memberships
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The cross-Application Task Inbox reads group admissions without an Application scope;
-- like own_memberships it exposes exactly the caller's own groups (app.groups).
DROP POLICY IF EXISTS own_group_memberships ON access.group_memberships;
CREATE POLICY own_group_memberships ON access.group_memberships FOR SELECT
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND group_name = ANY((SELECT NULLIF(current_setting('app.groups', true), ''))::text[]));

GRANT SELECT, INSERT, UPDATE, DELETE ON access.group_memberships TO egx_access;
-- The inbox policy's membership check runs as the querying module role (ADR-0053).
GRANT SELECT ON access.group_memberships TO egx_workflows;

-- The Task Inbox admits the assignee through a user or a group Membership (issue #174).
DROP POLICY IF EXISTS task_inbox ON workflows.human_tasks;
CREATE POLICY task_inbox ON workflows.human_tasks FOR SELECT
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND assignee_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid
           AND NOT ((SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid
                    = ANY(excluded_actor_ids))
           AND (EXISTS (SELECT 1 FROM access.application_memberships m
                        WHERE m.application_id = human_tasks.application_id
                          AND m.user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid)
                OR EXISTS (SELECT 1 FROM access.group_memberships gm
                           WHERE gm.application_id = human_tasks.application_id
                             AND gm.group_name = ANY(
                                 (SELECT NULLIF(current_setting('app.groups', true), ''))::text[]))));
