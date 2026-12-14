-- Attachments (ADR-0028, issue #79): every upload lands in quarantine under an
-- Application-scoped object key, and nobody can open it until the scanner returns Clean.
-- The row is the registry; the bytes live in SeaweedFS. partner_owner_id and uploaded_by
-- are written from the server, never from the request.
CREATE TABLE IF NOT EXISTS records.attachments (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    -- An upload belongs to the record or Human Task it will be attached to. It starts
    -- unbound: the Form uploads to a startId (or recordId) before the record write binds
    -- the id, so record_id stays NULL until the same transaction that writes the record
    -- sets it (#79 step 5, #191 sweeps the rest).
    record_id uuid,
    human_task_id uuid,
    field text NOT NULL,
    file_name text NOT NULL,
    declared_content_type text NOT NULL DEFAULT 'application/octet-stream',
    stored_content_type text NOT NULL,
    size_bytes bigint NOT NULL CHECK (size_bytes >= 0),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    scan_state text NOT NULL DEFAULT 'Quarantined'
        CHECK (scan_state IN ('Quarantined', 'Clean', 'Infected', 'Failed')),
    storage_key text NOT NULL UNIQUE,
    uploaded_by uuid NOT NULL,
    uploaded_at timestamptz NOT NULL DEFAULT now(),
    partner_owner_id uuid,
    FOREIGN KEY (application_id, human_task_id)
        REFERENCES workflows.human_tasks (application_id, id)
);
-- The scan worker claims the oldest quarantined row first; the partial index keeps that
-- lookup tiny however many Clean Attachments an Application accumulates.
CREATE INDEX IF NOT EXISTS attachments_quarantined ON records.attachments (uploaded_at)
    WHERE scan_state = 'Quarantined';

ALTER TABLE records.attachments ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.attachments FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.attachments;
CREATE POLICY isolation ON records.attachments
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- #77's RESTRICTIVE Partner policy, copied from records.business_records.
DROP POLICY IF EXISTS partner_scope ON records.attachments;
CREATE POLICY partner_scope ON records.attachments AS RESTRICTIVE
    USING (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid))
    WITH CHECK (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid));

-- The scan worker runs with no Application scope, like the resume worker: its own named,
-- deliberately broad policy lets it claim rows across Applications; every runtime role
-- still needs an Application scope.
DROP POLICY IF EXISTS scan_worker ON records.attachments;
CREATE POLICY scan_worker ON records.attachments
    USING (current_setting('app.scan_worker', true) = 'on')
    WITH CHECK (current_setting('app.scan_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE, DELETE ON records.attachments TO egx_records;
