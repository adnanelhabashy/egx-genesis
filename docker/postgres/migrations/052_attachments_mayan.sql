-- Mayan EDMS document store (ADR-0059): only Clean Attachments are pushed to Mayan; the
-- operation row is the durable claim (one per Attachment) with a server-owned correlation id,
-- so a retry reconciles an ambiguous remote create instead of creating a duplicate. Pre-existing
-- Clean rows are marked legacy_clean so they stay readable from egx-attachments with the same
-- Genesis authorization until the backfill stores them; legacy bytes never stand in for a
-- Mayan version once a link exists.
ALTER TABLE records.attachments
    ADD COLUMN IF NOT EXISTS mayan_document_id bigint,
    ADD COLUMN IF NOT EXISTS mayan_file_id bigint,
    ADD COLUMN IF NOT EXISTS mayan_state text NOT NULL DEFAULT 'None'
        CHECK (mayan_state IN ('None', 'Pending', 'Stored', 'Failed')),
    ADD COLUMN IF NOT EXISTS mayan_stored_at timestamptz,
    ADD COLUMN IF NOT EXISTS legacy_clean boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS mayan_search_state text NOT NULL DEFAULT 'Pending'
        CHECK (mayan_search_state IN ('Pending', 'Ready', 'Missed')),
    ADD COLUMN IF NOT EXISTS mayan_search_checks integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS mayan_search_checked_at timestamptz;

UPDATE records.attachments
SET legacy_clean = true
WHERE scan_state = 'Clean' AND mayan_document_id IS NULL AND legacy_clean = false;

CREATE UNIQUE INDEX IF NOT EXISTS attachments_application_id_id
    ON records.attachments (application_id, id);
CREATE UNIQUE INDEX IF NOT EXISTS attachments_mayan_document
    ON records.attachments (mayan_document_id) WHERE mayan_document_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS attachments_mayan_unlinked
    ON records.attachments (uploaded_at, id)
    WHERE scan_state = 'Clean' AND mayan_document_id IS NULL;

-- One durable operation per Attachment. correlation_id is server-owned and written into the
-- Mayan document label/metadata before the upload request; State Reconciling means the remote
-- outcome is unknown and must be looked up by correlation before any second create.
CREATE TABLE IF NOT EXISTS records.attachment_mayan_operations (
    attachment_id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    correlation_id uuid NOT NULL UNIQUE,
    state text NOT NULL DEFAULT 'Pending'
        CHECK (state IN ('Pending', 'InFlight', 'Reconciling', 'Stored', 'Failed')),
    attempts integer NOT NULL DEFAULT 0,
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    claimed_at timestamptz,
    last_error text,
    mayan_document_id bigint,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    FOREIGN KEY (application_id, attachment_id)
        REFERENCES records.attachments (application_id, id)
);
CREATE INDEX IF NOT EXISTS attachment_mayan_operations_claim
    ON records.attachment_mayan_operations (next_attempt_at, attachment_id)
    WHERE state IN ('Pending', 'Reconciling', 'InFlight');

ALTER TABLE records.attachment_mayan_operations ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.attachment_mayan_operations FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.attachment_mayan_operations;
CREATE POLICY isolation ON records.attachment_mayan_operations
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The Mayan push worker claims operations across Applications, like the scan worker.
DROP POLICY IF EXISTS mayan_worker ON records.attachment_mayan_operations;
CREATE POLICY mayan_worker ON records.attachment_mayan_operations
    USING (current_setting('app.mayan_worker', true) = 'on')
    WITH CHECK (current_setting('app.mayan_worker', true) = 'on');

DROP POLICY IF EXISTS mayan_worker ON records.attachments;
CREATE POLICY mayan_worker ON records.attachments
    USING (current_setting('app.mayan_worker', true) = 'on')
    WITH CHECK (current_setting('app.mayan_worker', true) = 'on');

-- The ClamAV scan worker enqueues the push operation in the same transaction as the Clean
-- verdict, under its own named scope.
DROP POLICY IF EXISTS scan_worker ON records.attachment_mayan_operations;
CREATE POLICY scan_worker ON records.attachment_mayan_operations
    USING (current_setting('app.scan_worker', true) = 'on')
    WITH CHECK (current_setting('app.scan_worker', true) = 'on');

-- The Genesis-owned Mayan document type per Application (created once, null retention).
CREATE TABLE IF NOT EXISTS records.mayan_document_types (
    application_id uuid PRIMARY KEY,
    document_type_id bigint NOT NULL UNIQUE,
    created_at timestamptz NOT NULL DEFAULT now()
);

ALTER TABLE records.mayan_document_types ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.mayan_document_types FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.mayan_document_types;
CREATE POLICY isolation ON records.mayan_document_types
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS mayan_worker ON records.mayan_document_types;
CREATE POLICY mayan_worker ON records.mayan_document_types
    USING (current_setting('app.mayan_worker', true) = 'on')
    WITH CHECK (current_setting('app.mayan_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE, DELETE ON records.attachment_mayan_operations TO egx_records;
GRANT SELECT, INSERT, UPDATE, DELETE ON records.mayan_document_types TO egx_records;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_records;

-- Incidents may record an exhausted Mayan push/reconciliation or retention drift.
DO $$
DECLARE existing record;
BEGIN
    FOR existing IN
        SELECT conname FROM pg_constraint
        WHERE conrelid = 'integrations.incidents'::regclass AND contype = 'c'
          AND pg_get_constraintdef(oid) LIKE '%kind%'
    LOOP
        EXECUTE format('ALTER TABLE integrations.incidents DROP CONSTRAINT %I', existing.conname);
    END LOOP;
END $$;
ALTER TABLE integrations.incidents ADD CONSTRAINT incidents_kind_check
    CHECK (kind IN ('data_operation', 'resume_failed', 'activity_faulted', 'start_failed',
                    'attachment_mayan'));
