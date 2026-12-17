-- Reporting Views (#117, ADR-0051): one generated flat view per Application, Release,
-- Entity and Application Role. bootstrap.sql owns the reports schema (egx_ddl) and the
-- egx_reporting login; migrations contain no CREATE SCHEMA, CREATE ROLE or passwords.
CREATE TABLE IF NOT EXISTS records.reporting_views (
    application_id uuid NOT NULL,
    release_no integer NOT NULL,
    definition_key text NOT NULL,
    entity text NOT NULL,
    role_name text NOT NULL,
    view_name text NOT NULL,
    columns text[] NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, release_no, entity, role_name)
);

ALTER TABLE records.reporting_views ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.reporting_views FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.reporting_views;
CREATE POLICY isolation ON records.reporting_views
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- Generated views are replaced on Rollback, never edited in place.
GRANT SELECT, INSERT, DELETE ON records.reporting_views TO egx_records;
