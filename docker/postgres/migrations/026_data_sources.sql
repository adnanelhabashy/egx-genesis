-- Data Sources (#246): the Admin registers an integration endpoint with its mode, production
-- flag, allowed hosts and a Secret Reference. The credential itself lives in OpenBao; this row
-- holds only the reference, so no Definition, audit row or package ever carries the secret.
CREATE TABLE integrations.data_sources (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    application_id uuid NOT NULL,
    key text NOT NULL,
    name text NOT NULL,
    kind text NOT NULL,
    mode text NOT NULL CHECK (mode IN ('read_only', 'read_write')),
    is_production boolean NOT NULL DEFAULT false,
    secret_reference text NOT NULL,
    allowed_hosts text[] NOT NULL DEFAULT '{}',
    settings jsonb NOT NULL DEFAULT '{}',
    created_by uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (application_id, key)
);

ALTER TABLE integrations.data_sources ENABLE ROW LEVEL SECURITY;
ALTER TABLE integrations.data_sources FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON integrations.data_sources;
CREATE POLICY isolation ON integrations.data_sources
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON integrations.data_sources TO egx_integrations;
