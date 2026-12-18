-- Migration planner (#99, ADR-0018): one journal row per (application, entity, version, step)
-- so a crash mid-plan resumes at the next unfinished step, and quarantine for rows that fail
-- type conversion during a copyFrom backfill. Idempotent; applied by egx_migrator.

CREATE TABLE IF NOT EXISTS records.migration_journal (
    application_id uuid NOT NULL,
    entity text NOT NULL,
    version integer NOT NULL,
    step integer NOT NULL,
    state text NOT NULL CHECK (state IN ('running', 'done', 'failed')),
    error text,
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, entity, version, step)
);
ALTER TABLE records.migration_journal ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.migration_journal FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS isolation ON records.migration_journal;
CREATE POLICY isolation ON records.migration_journal
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
GRANT SELECT, INSERT, UPDATE ON records.migration_journal TO egx_ddl;
GRANT SELECT, INSERT, UPDATE ON records.migration_journal TO egx_records;

CREATE TABLE IF NOT EXISTS records.migration_quarantine (
    seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    application_id uuid NOT NULL,
    entity text NOT NULL,
    field text NOT NULL,
    record_id uuid NOT NULL,
    raw_value jsonb,
    reason text NOT NULL,
    quarantined_at timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE records.migration_quarantine ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.migration_quarantine FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS isolation ON records.migration_quarantine;
CREATE POLICY isolation ON records.migration_quarantine
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
CREATE INDEX IF NOT EXISTS migration_quarantine_record
    ON records.migration_quarantine (application_id, entity, record_id);
GRANT SELECT, INSERT ON records.migration_quarantine TO egx_records;
GRANT SELECT, INSERT ON records.migration_quarantine TO egx_ddl;
GRANT USAGE ON SEQUENCE records.migration_quarantine_seq_seq TO egx_records, egx_ddl;

-- Retired-field cleanup drops the column and appends its audit row in one egx_ddl transaction.
GRANT USAGE ON SCHEMA audit TO egx_ddl;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_ddl;
