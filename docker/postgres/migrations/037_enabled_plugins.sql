-- Code plugins (ADR-0056, issue #163): a Release pins the enabled plugins by id and version,
-- and each Application enables the installed plugins it may use. The enabled set is ordinary
-- Application data, behind the same RLS isolation as every other shared table. Idempotent;
-- applied by the versioned migration runner (issue #221).

ALTER TABLE applications.releases
    ADD COLUMN IF NOT EXISTS plugins jsonb NOT NULL DEFAULT '[]'::jsonb;

CREATE TABLE IF NOT EXISTS applications.enabled_plugins (
    application_id uuid NOT NULL,
    plugin_id text NOT NULL,
    plugin_version text NOT NULL,
    enabled_by uuid NOT NULL,
    enabled_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, plugin_id)
);

ALTER TABLE applications.enabled_plugins ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.enabled_plugins FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON applications.enabled_plugins;
CREATE POLICY isolation ON applications.enabled_plugins
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON applications.enabled_plugins TO egx_applications;
