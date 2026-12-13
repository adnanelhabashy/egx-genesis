-- Entry Point starts (#178, ADR-0006, ADR-0013): the API commits a Reserved row before
-- anything runs, the worker claims it with a single Reserved -> Starting UPDATE, and the
-- started instance is stored beside the record it acts on. One startId produces one record
-- and one instance even on a double-click, a retry or a crash between the two writes.
-- workflow_starts doubles as the scheduled-start ledger: a cron fire is keyed by a UUIDv5 of
-- its Application, Entry Point and fire time, so two hosts that fire the same cron insert one row.
CREATE TABLE IF NOT EXISTS workflows.workflow_starts (
    application_id uuid NOT NULL,
    requester_id uuid NOT NULL,
    start_id uuid NOT NULL,
    entry_point text NOT NULL,
    record_id uuid,
    release_no integer NOT NULL,
    state text NOT NULL DEFAULT 'Reserved'
        CHECK (state IN ('Reserved', 'Starting', 'Started', 'Failed')),
    claimed_at timestamptz,
    -- Elsa 3's IWorkflowInstanceStore ids are 16-hex strings, not UUIDs (the same form
    -- workflows.human_tasks.workflow_instance_id already stores), so the real id is kept.
    instance_id text,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, requester_id, start_id)
);
CREATE INDEX IF NOT EXISTS workflow_starts_start
    ON workflows.workflow_starts (application_id, start_id);
CREATE INDEX IF NOT EXISTS workflow_starts_record
    ON workflows.workflow_starts (application_id, record_id);

-- The Workflow Instance a start produced, with the Release and Definition Version it pinned
-- (ADR-0006): a Rollback changes only new starts, never a running instance.
CREATE TABLE IF NOT EXISTS workflows.workflow_instances (
    application_id uuid NOT NULL,
    instance_id text NOT NULL,
    definition_key text NOT NULL,
    release_no integer NOT NULL,
    started_by text NOT NULL,
    started_at timestamptz NOT NULL DEFAULT now(),
    state text NOT NULL,
    record_id uuid NOT NULL,
    PRIMARY KEY (application_id, instance_id)
);
CREATE INDEX IF NOT EXISTS workflow_instances_record
    ON workflows.workflow_instances (application_id, record_id);
CREATE INDEX IF NOT EXISTS workflow_instances_release
    ON workflows.workflow_instances (application_id, release_no);

GRANT SELECT, INSERT, UPDATE ON workflows.workflow_starts TO egx_workflows;
GRANT SELECT, INSERT, UPDATE ON workflows.workflow_instances TO egx_workflows;

-- The runtime role never bypasses RLS: both tables are forced and isolated by Application.
ALTER TABLE workflows.workflow_starts ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.workflow_starts FORCE ROW LEVEL SECURITY;
ALTER TABLE workflows.workflow_instances ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.workflow_instances FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON workflows.workflow_starts;
CREATE POLICY isolation ON workflows.workflow_starts
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON workflows.workflow_instances;
CREATE POLICY isolation ON workflows.workflow_instances
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
