-- T8 Signature Step (ADR-0060): the step's signature settings are frozen on the task at
-- creation, the owner-only Saved Signature Image store is encrypted at rest (AES-256-GCM,
-- key by Secret Reference), and one durable operation row per task id + action makes a
-- retried signing request reuse the already-produced Signed Copy. Signed Copies are new
-- private Mayan documents; the original Attachment row and bytes are never edited.

ALTER TABLE workflows.human_tasks
    ADD COLUMN IF NOT EXISTS signature jsonb NOT NULL DEFAULT '{}'::jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'human_tasks_signature_object'
          AND conrelid = 'workflows.human_tasks'::regclass
    ) THEN
        ALTER TABLE workflows.human_tasks
            ADD CONSTRAINT human_tasks_signature_object
            CHECK (jsonb_typeof(signature) = 'object');
    END IF;
END $$;

-- Owner-only Saved Signature Images. Outside the Attachment namespaces; the bytes are
-- encrypted with AES-256-GCM, the key resolved by reference from the secret store.
CREATE TABLE IF NOT EXISTS records.saved_signature_images (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    content_type text NOT NULL CHECK (content_type IN ('image/png', 'image/jpeg')),
    width integer NOT NULL CHECK (width > 0 AND width <= 1024),
    height integer NOT NULL CHECK (height > 0 AND height <= 1024),
    size_bytes integer NOT NULL CHECK (size_bytes > 0),
    sha256 text NOT NULL,
    nonce bytea NOT NULL,
    ciphertext bytea NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS saved_signature_images_owner
    ON records.saved_signature_images (application_id, owner_id, created_at DESC);

ALTER TABLE records.saved_signature_images ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.saved_signature_images FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.saved_signature_images;
CREATE POLICY isolation ON records.saved_signature_images
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- One durable operation per task id + action. The deterministic Mayan label
-- genesis-signed-<taskId>-<action> is reconciled before any create, so a retry or two
-- concurrent attempts never produce a second Signed Copy.
CREATE TABLE IF NOT EXISTS records.signature_operations (
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    action text NOT NULL,
    actor_id uuid NOT NULL,
    actor_name text NOT NULL DEFAULT '',
    method text NOT NULL CHECK (method IN ('draw', 'saved-image')),
    attachment_id uuid NOT NULL,
    field text NOT NULL,
    placement jsonb NOT NULL,
    original_sha256 text NOT NULL,
    original_document_id bigint,
    original_file_id bigint,
    signed_sha256 text NOT NULL,
    signed_document_id bigint NOT NULL,
    signed_file_id bigint NOT NULL,
    staged_key text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, human_task_id, action)
);
CREATE INDEX IF NOT EXISTS signature_operations_task
    ON records.signature_operations (application_id, human_task_id);

ALTER TABLE records.signature_operations ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.signature_operations FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.signature_operations;
CREATE POLICY isolation ON records.signature_operations
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON records.saved_signature_images TO egx_records;
GRANT SELECT, INSERT, UPDATE, DELETE ON records.signature_operations TO egx_records;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_records;
