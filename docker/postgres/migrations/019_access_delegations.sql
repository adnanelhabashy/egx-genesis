-- Out-of-office delegation (ADR-0048, issue #84): a person hands their named Human Tasks
-- to a colleague for a date range, only while the colleague holds the same Application
-- Role. The row is Application-owned, so the same deny-when-missing isolation policy as
-- every other Application table applies.
CREATE TABLE access.delegations (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    delegator_id uuid NOT NULL,
    delegate_id uuid NOT NULL,
    role_name text NOT NULL,
    from_date date NOT NULL,
    to_date date NOT NULL,
    partner_owner_id uuid,
    created_at timestamptz NOT NULL DEFAULT now(),
    revoked_at timestamptz,
    CONSTRAINT delegation_date_range CHECK (to_date >= from_date),
    CONSTRAINT delegation_not_self CHECK (delegate_id <> delegator_id)
);
ALTER TABLE access.delegations ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.delegations FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS isolation ON access.delegations;
CREATE POLICY isolation ON access.delegations
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
-- Revocation is an UPDATE (revoked_at), so no DELETE grant.
GRANT SELECT, INSERT, UPDATE ON access.delegations TO egx_access;
-- Workflows resolves a delegation while opening a task, under its Application scope.
GRANT SELECT ON access.delegations TO egx_workflows;

-- Who completed a delegated task on the delegator's behalf (issue #84); OpenTask sets it
-- and CompleteTask names both people in the task history and the audit.
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS on_behalf_of uuid;
