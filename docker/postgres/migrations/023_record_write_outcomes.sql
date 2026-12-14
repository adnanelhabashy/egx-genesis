-- Record Activities (#249): one Update Record write per (instance, activity), so a replayed
-- resume returns the stored outcome instead of writing the record a second time. The row
-- commits in the same transaction as the record change and its audit row.
CREATE TABLE IF NOT EXISTS workflows.record_write_outcomes (
    application_id uuid NOT NULL,
    instance_id text NOT NULL,
    activity_id text NOT NULL,
    record_id uuid NOT NULL,
    revision integer NOT NULL,
    data jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, instance_id, activity_id)
);

GRANT SELECT, INSERT ON workflows.record_write_outcomes TO egx_workflows;

ALTER TABLE workflows.record_write_outcomes ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.record_write_outcomes FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON workflows.record_write_outcomes;
CREATE POLICY isolation ON workflows.record_write_outcomes
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
