-- Managed Table DDL (#98): egx_ddl reads business_records.data_model_version for #117's
-- Record Store view, and registers the app_<slug>.<entity> table it generated so Records
-- can route an Entity to its Managed Table without egx_records reading the Application
-- registry. Idempotent; applied by egx_migrator.
GRANT SELECT (data_model_version) ON records.business_records TO egx_ddl;

CREATE TABLE IF NOT EXISTS records.managed_tables (
    application_id uuid NOT NULL,
    entity text NOT NULL,
    schema_name text NOT NULL,
    table_name text NOT NULL,
    PRIMARY KEY (application_id, entity)
);

ALTER TABLE records.managed_tables ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.managed_tables FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.managed_tables;
CREATE POLICY isolation ON records.managed_tables
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The DDL login provisions a table and registers its schema name in the same transaction.
DROP POLICY IF EXISTS ddl_provision ON records.managed_tables;
CREATE POLICY ddl_provision ON records.managed_tables TO egx_ddl
    USING (true) WITH CHECK (true);

GRANT SELECT, INSERT, UPDATE, DELETE ON records.managed_tables TO egx_records;
GRANT SELECT, INSERT, UPDATE ON records.managed_tables TO egx_ddl;
