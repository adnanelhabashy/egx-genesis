-- Full pinning and Admin bulk actions on running instances (#74, ADR-0006, ADR-0054).
-- A Workflow Instance now names the step it waits on and when it finished or was cancelled,
-- so the Admin lists by Release and step. A bulk cancel is a request the worker claims and
-- performs inside the Application's Elsa tenant; a restart is a ledger row keyed by the
-- caller's idempotency key, so a retried request starts nothing twice.
-- Idempotent; applied by the versioned migration runner (issue #221).

ALTER TABLE workflows.workflow_instances ADD COLUMN IF NOT EXISTS current_step text;
ALTER TABLE workflows.workflow_instances ADD COLUMN IF NOT EXISTS finished_at timestamptz;
ALTER TABLE workflows.workflow_instances ADD COLUMN IF NOT EXISTS cancelled_at timestamptz;
ALTER TABLE workflows.workflow_instances ADD COLUMN IF NOT EXISTS cancelled_by uuid;
CREATE INDEX IF NOT EXISTS workflow_instances_step_state
    ON workflows.workflow_instances (application_id, current_step, state);
-- A restart finds the start row that produced its source instance.
CREATE INDEX IF NOT EXISTS workflow_starts_instance
    ON workflows.workflow_starts (application_id, instance_id);

-- The API writes a Pending row in the action's transaction; the worker claims it with
-- UPDATE … RETURNING, cancels the instance in Elsa and marks it Done. A later cancel of the
-- same instance updates the finished row back to Pending with the new reason.
CREATE TABLE IF NOT EXISTS workflows.instance_cancel_requests (
    application_id uuid NOT NULL,
    instance_id text NOT NULL,
    requested_by uuid NOT NULL,
    reason text NOT NULL,
    requested_at timestamptz NOT NULL DEFAULT now(),
    state text NOT NULL DEFAULT 'Pending' CHECK (state IN ('Pending', 'Claimed', 'Done')),
    claimed_at timestamptz,
    PRIMARY KEY (application_id, instance_id)
);

-- One row per idempotency key and source instance: a retried restart returns the start id it
-- already wrote, and the start path fills new_instance_id once Elsa created the instance.
CREATE TABLE IF NOT EXISTS workflows.instance_restarts (
    application_id uuid NOT NULL,
    idempotency_key text NOT NULL CHECK (idempotency_key ~ '^[A-Za-z0-9_-]{1,128}$'),
    source_instance_id text NOT NULL,
    start_id uuid NOT NULL,
    new_instance_id text,
    requested_by uuid NOT NULL,
    reason text NOT NULL,
    requested_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, idempotency_key, source_instance_id)
);

GRANT SELECT, INSERT, UPDATE ON workflows.instance_cancel_requests TO egx_workflows;
GRANT SELECT, INSERT, UPDATE ON workflows.instance_restarts TO egx_workflows;

ALTER TABLE workflows.instance_cancel_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.instance_cancel_requests FORCE ROW LEVEL SECURITY;
ALTER TABLE workflows.instance_restarts ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.instance_restarts FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON workflows.instance_cancel_requests;
CREATE POLICY isolation ON workflows.instance_cancel_requests
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
DROP POLICY IF EXISTS isolation ON workflows.instance_restarts;
CREATE POLICY isolation ON workflows.instance_restarts
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- Only the cancel worker sets this named scope: it claims pending requests across
-- Applications and marks them Done, and can do nothing else with either table.
DROP POLICY IF EXISTS cancel_worker_select ON workflows.instance_cancel_requests;
CREATE POLICY cancel_worker_select ON workflows.instance_cancel_requests FOR SELECT
    USING (current_setting('app.resume_worker', true) = 'on');
DROP POLICY IF EXISTS cancel_worker_update ON workflows.instance_cancel_requests;
CREATE POLICY cancel_worker_update ON workflows.instance_cancel_requests FOR UPDATE
    USING (current_setting('app.resume_worker', true) = 'on')
    WITH CHECK (current_setting('app.resume_worker', true) = 'on');
