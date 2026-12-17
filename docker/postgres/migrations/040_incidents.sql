-- Retries and Incidents (#95, ADR-0040): an Incident records one failed Data Operation,
-- exhausted Workflow resume, faulted Activity or failed Entry Point start per source.
-- INCIDENTS detail holds only outcome and errorCode, never record values or credentials.
CREATE TABLE IF NOT EXISTS integrations.incidents (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    application_id uuid NOT NULL,
    workflow_instance_id uuid,
    activity_id text,
    data_operation_key text,
    kind text NOT NULL CHECK (kind IN ('data_operation', 'resume_failed', 'activity_faulted', 'start_failed')),
    source_key text NOT NULL,
    attempt integer NOT NULL DEFAULT 1,
    state text NOT NULL DEFAULT 'open' CHECK (state IN ('open', 'closed')),
    detail jsonb NOT NULL DEFAULT '{}'::jsonb,
    opened_at timestamptz NOT NULL DEFAULT now(),
    closed_at timestamptz,
    closed_by text,
    resume_requested_at timestamptz,
    resume_claimed_at timestamptz,
    UNIQUE (application_id, id),
    UNIQUE (application_id, source_key)
);
CREATE INDEX IF NOT EXISTS incidents_application_opened
    ON integrations.incidents (application_id, opened_at, id);

ALTER TABLE integrations.incidents ENABLE ROW LEVEL SECURITY;
ALTER TABLE integrations.incidents FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON integrations.incidents;
CREATE POLICY isolation ON integrations.incidents
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The worker claims data_operation resume requests across Applications, like the
-- resume_outbox worker; without app.resume_worker the setting is unset and the policy
-- matches nothing, so the Application isolation above still fails closed.
DROP POLICY IF EXISTS incident_resume_worker ON integrations.incidents;
DROP POLICY IF EXISTS incident_resume_worker_select ON integrations.incidents;
CREATE POLICY incident_resume_worker_select ON integrations.incidents FOR SELECT
    USING (current_setting('app.resume_worker', true) = 'on');
DROP POLICY IF EXISTS incident_resume_worker_update ON integrations.incidents;
CREATE POLICY incident_resume_worker_update ON integrations.incidents FOR UPDATE
    USING (current_setting('app.resume_worker', true) = 'on')
    WITH CHECK (current_setting('app.resume_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE ON integrations.incidents TO egx_integrations;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_integrations;

-- Append-only Incident action log: the runtime role may only SELECT and INSERT.
CREATE TABLE IF NOT EXISTS integrations.incident_actions (
    seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    application_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    action text NOT NULL CHECK (action IN ('retry', 'cancel', 'resolve')),
    reason text NOT NULL CHECK (length(btrim(reason)) BETWEEN 1 AND 2000),
    actor_id uuid NOT NULL,
    acted_at timestamptz NOT NULL DEFAULT now(),
    FOREIGN KEY (application_id, incident_id)
        REFERENCES integrations.incidents (application_id, id)
);

ALTER TABLE integrations.incident_actions ENABLE ROW LEVEL SECURITY;
ALTER TABLE integrations.incident_actions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON integrations.incident_actions;
CREATE POLICY isolation ON integrations.incident_actions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The resume worker reads the latest action to know whether a data_operation Incident
-- asks for retry or resolve; without the worker scope this matches nothing.
DROP POLICY IF EXISTS incident_action_worker ON integrations.incident_actions;
CREATE POLICY incident_action_worker ON integrations.incident_actions FOR SELECT
    USING (current_setting('app.resume_worker', true) = 'on');

GRANT SELECT, INSERT ON integrations.incident_actions TO egx_integrations;
REVOKE UPDATE, DELETE ON integrations.incident_actions FROM egx_integrations;
