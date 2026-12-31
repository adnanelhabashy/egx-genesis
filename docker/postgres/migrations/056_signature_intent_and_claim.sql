-- T8/T15 review fixes: a review-time signing intent binds the previewed source (exact
-- Attachment, SHA-256, Mayan document/file/version and assignment revision) to the
-- completion, and the signature operation row becomes a durable preflight claim taken before
-- any remote staging/upload (fenced by claim_seq, reconciled by the deterministic Mayan
-- label, never overwriting a committed winner).

CREATE TABLE IF NOT EXISTS records.signature_intents (
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    actor_id uuid NOT NULL,
    assignment_revision integer NOT NULL,
    record_id uuid NOT NULL,
    field text NOT NULL,
    attachment_id uuid NOT NULL,
    original_sha256 text NOT NULL,
    mayan_document_id bigint NOT NULL,
    mayan_file_id bigint NOT NULL,
    mayan_version_id bigint NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, human_task_id, actor_id)
);

ALTER TABLE records.signature_intents ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.signature_intents FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.signature_intents;
CREATE POLICY isolation ON records.signature_intents
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON records.signature_intents TO egx_records;

-- The operation row is claimed before staging/upload; signed ids are filled in only by the
-- fenced winner. Existing rows are treated as committed operations.
ALTER TABLE records.signature_operations
    ADD COLUMN IF NOT EXISTS assignment_revision integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS state text NOT NULL DEFAULT 'Committed'
        CHECK (state IN ('InFlight', 'Reconciling', 'Committed', 'Failed')),
    ADD COLUMN IF NOT EXISTS claim_seq bigint NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS claimed_at timestamptz,
    ADD COLUMN IF NOT EXISTS attempts integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS upload_forwarded boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS last_error text;

ALTER TABLE records.signature_operations
    ALTER COLUMN signed_sha256 DROP NOT NULL,
    ALTER COLUMN signed_document_id DROP NOT NULL,
    ALTER COLUMN signed_file_id DROP NOT NULL,
    ALTER COLUMN staged_key DROP NOT NULL;
