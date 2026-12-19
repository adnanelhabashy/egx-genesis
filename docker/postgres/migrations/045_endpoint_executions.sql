-- Asynchronous Endpoints (ADR-0008, issue #91): a durable Execution per accepted
-- async Endpoint request. States are exactly Accepted -> Claimed -> Succeeded|Failed.
-- The worker sets SET LOCAL app.execution_worker = 'on' to claim and complete rows
-- across Applications; without it the table shows no rows to the worker role.
CREATE TABLE endpoints.executions (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    endpoint_key text NOT NULL,
    caller_kind text NOT NULL,
    caller_id text NOT NULL,
    caller_groups text[] NOT NULL DEFAULT '{}',
    partner_owner_id uuid,
    request_body text,
    state text NOT NULL CHECK (state IN ('Accepted', 'Claimed', 'Succeeded', 'Failed')),
    status_url text NOT NULL,
    result_status integer,
    result_body text,
    error text,
    created_at timestamptz NOT NULL DEFAULT now(),
    started_at timestamptz,
    finished_at timestamptz
);

CREATE INDEX executions_pending ON endpoints.executions (created_at)
    WHERE state IN ('Accepted', 'Claimed');

ALTER TABLE endpoints.executions ENABLE ROW LEVEL SECURITY;
ALTER TABLE endpoints.executions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON endpoints.executions;
CREATE POLICY isolation ON endpoints.executions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- #77's RESTRICTIVE Partner policy, plus the worker clause the cross-Application claim needs.
DROP POLICY IF EXISTS partner_scope ON endpoints.executions;
CREATE POLICY partner_scope ON endpoints.executions AS RESTRICTIVE
    USING (current_setting('app.execution_worker', true) = 'on'
           OR CASE current_setting('app.partner_mode', true)
                  WHEN 'internal' THEN true
                  WHEN 'partner' THEN partner_owner_id = NULLIF(current_setting('app.partner_id', true), '')::uuid
                  ELSE false
              END)
    WITH CHECK (current_setting('app.execution_worker', true) = 'on'
           OR CASE current_setting('app.partner_mode', true)
                  WHEN 'internal' THEN true
                  WHEN 'partner' THEN partner_owner_id = NULLIF(current_setting('app.partner_id', true), '')::uuid
                  ELSE false
              END);

DROP POLICY IF EXISTS execution_worker_select ON endpoints.executions;
CREATE POLICY execution_worker_select ON endpoints.executions FOR SELECT
    USING (current_setting('app.execution_worker', true) = 'on');

DROP POLICY IF EXISTS execution_worker_update ON endpoints.executions;
CREATE POLICY execution_worker_update ON endpoints.executions FOR UPDATE
    USING (current_setting('app.execution_worker', true) = 'on')
    WITH CHECK (current_setting('app.execution_worker', true) = 'on');

-- Retention sets only app.execution_worker; FOR SELECT/UPDATE policies do not apply to DELETE.
DROP POLICY IF EXISTS execution_worker_delete ON endpoints.executions;
CREATE POLICY execution_worker_delete ON endpoints.executions FOR DELETE
    USING (current_setting('app.execution_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE, DELETE ON endpoints.executions TO egx_endpoints;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_endpoints; -- from #220
