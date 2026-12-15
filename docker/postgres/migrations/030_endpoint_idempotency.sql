-- Endpoint idempotency (ADR-0008, issue #87): one row per (Application, caller, Endpoint,
-- Idempotency-Key). Responses are stored as text so replays are byte-identical (#53), and
-- partner_id pins the Partner scope resolved when the request was claimed. The retention
-- worker deletes across Applications through the dedicated egx_retention login, not a
-- user-settable GUC. Idempotent; applied by the versioned migration runner (issue #221).

CREATE TABLE IF NOT EXISTS endpoints.idempotency (
    application_id uuid NOT NULL,
    caller_kind text NOT NULL CHECK (caller_kind IN ('user', 'service')),
    caller_id text NOT NULL,
    endpoint_key text NOT NULL,
    idempotency_key text NOT NULL,
    payload_hash bytea NOT NULL,
    partner_id uuid,
    status_code integer,
    response_body text,
    response_type text,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, caller_kind, caller_id, endpoint_key, idempotency_key)
);
ALTER TABLE endpoints.idempotency ADD COLUMN IF NOT EXISTS partner_id uuid;
CREATE INDEX IF NOT EXISTS idempotency_created_at ON endpoints.idempotency (created_at);

ALTER TABLE endpoints.idempotency ENABLE ROW LEVEL SECURITY;
ALTER TABLE endpoints.idempotency FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON endpoints.idempotency;
CREATE POLICY isolation ON endpoints.idempotency
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS retention_worker ON endpoints.idempotency;
CREATE POLICY retention_worker ON endpoints.idempotency
    USING (current_user = 'egx_retention')
    WITH CHECK (current_user = 'egx_retention');

GRANT SELECT, DELETE ON endpoints.idempotency TO egx_retention;
GRANT SELECT, INSERT, UPDATE, DELETE ON endpoints.idempotency TO egx_endpoints;
