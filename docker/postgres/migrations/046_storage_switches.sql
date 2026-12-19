-- One-way Record Store -> Managed Table Storage Mode switch (#100, ADR-0009): Reviewer
-- approves, Admin runs; every transition and backfill batch is appended to an immutable
-- journal so a crash mid-backfill resumes from the last committed batch. Idempotent;
-- applied by egx_migrator.

CREATE TABLE IF NOT EXISTS records.storage_switches (
    application_id uuid NOT NULL,
    entity text NOT NULL,
    state text NOT NULL CHECK (state IN ('Requested','Approved','Backfilling','DualWrite','CutOver','Done')),
    requested_by uuid NOT NULL,
    approved_by uuid,
    started_at timestamptz,
    cut_over_at timestamptz,
    finished_at timestamptz,
    PRIMARY KEY (application_id, entity)
);

CREATE TABLE IF NOT EXISTS records.storage_switch_journal (
    application_id uuid NOT NULL,
    entity text NOT NULL,
    seq bigint GENERATED ALWAYS AS IDENTITY,
    step text NOT NULL,
    state text NOT NULL,
    batch_no integer,
    batched integer NOT NULL DEFAULT 0,
    quarantined integer NOT NULL DEFAULT 0,
    detail jsonb,
    occurred_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, entity, seq),
    FOREIGN KEY (application_id, entity)
        REFERENCES records.storage_switches (application_id, entity)
);

ALTER TABLE records.storage_switches ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.storage_switches FORCE ROW LEVEL SECURITY;
ALTER TABLE records.storage_switch_journal ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.storage_switch_journal FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.storage_switches;
CREATE POLICY isolation ON records.storage_switches
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
DROP POLICY IF EXISTS isolation ON records.storage_switch_journal;
CREATE POLICY isolation ON records.storage_switch_journal
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

CREATE INDEX IF NOT EXISTS storage_switch_journal_step
    ON records.storage_switch_journal (application_id, entity, step, batch_no);

GRANT SELECT, INSERT, UPDATE ON records.storage_switches TO egx_records;
GRANT SELECT, INSERT ON records.storage_switch_journal TO egx_records;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA records TO egx_records;
