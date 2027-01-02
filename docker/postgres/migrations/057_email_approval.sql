-- T9 Email Approval (ADR-0061): the step's Email Approval settings are snapshotted on the task
-- at creation; the approval token row is hash-only and bound to the task, assignment revision
-- and immutable source; TOTP credentials are per user with a sealed secret; verification
-- tickets are short-lived server-side sessions bound to the token. The raw token exists only
-- in the sealed T11 delivery row (email.email_deliveries.url_cipher) and is wiped after send.
-- The email schema tables are platform-level (hashes/ciphertext only), like T11's deliveries.

ALTER TABLE workflows.human_tasks
    ADD COLUMN IF NOT EXISTS email_approval jsonb NOT NULL DEFAULT '{}'::jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'human_tasks_email_approval_object'
          AND conrelid = 'workflows.human_tasks'::regclass
    ) THEN
        ALTER TABLE workflows.human_tasks
            ADD CONSTRAINT human_tasks_email_approval_object
            CHECK (jsonb_typeof(email_approval) = 'object');
    END IF;
END $$;

-- A reissued token supersedes the old delivery row so a queued outbox retry cannot send it.
ALTER TABLE email.email_deliveries
    ADD COLUMN IF NOT EXISTS token_id uuid;

CREATE TABLE IF NOT EXISTS email.approval_tokens (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    approver_id uuid NOT NULL,
    assignment_revision integer NOT NULL CHECK (assignment_revision > 0),
    token_hash text NOT NULL UNIQUE CHECK (token_hash ~ '^[0-9a-f]{64}$'),
    record_id uuid NOT NULL,
    field text NOT NULL,
    attachment_id uuid NOT NULL,
    source_sha256 text NOT NULL CHECK (source_sha256 ~ '^[0-9a-f]{64}$'),
    mayan_document_id bigint NOT NULL,
    mayan_file_id bigint NOT NULL,
    mayan_version_id bigint NOT NULL,
    expires_at timestamptz NOT NULL,
    consumed_at timestamptz,
    consumed_outcome text,
    consumed_ticket_id uuid,
    invalidated_at timestamptz,
    invalidation_reason text,
    created_at timestamptz NOT NULL DEFAULT now()
);
-- At most one active token per task; issuing a new one invalidates the old first.
CREATE UNIQUE INDEX IF NOT EXISTS approval_tokens_one_active_per_task
    ON email.approval_tokens (application_id, human_task_id)
    WHERE consumed_at IS NULL AND invalidated_at IS NULL;
CREATE INDEX IF NOT EXISTS approval_tokens_approver
    ON email.approval_tokens (approver_id, created_at DESC);

CREATE TABLE IF NOT EXISTS email.approver_totp_credentials (
    user_id uuid PRIMARY KEY,
    secret_cipher text,
    enrollment_revision integer NOT NULL DEFAULT 1,
    confirmed_at timestamptz,
    last_timestep bigint,
    failed_count integer NOT NULL DEFAULT 0,
    locked_until timestamptz,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS email.approval_tickets (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    token_id uuid NOT NULL REFERENCES email.approval_tokens (id),
    token_hash text NOT NULL CHECK (token_hash ~ '^[0-9a-f]{64}$'),
    approver_id uuid NOT NULL,
    enrollment_revision integer NOT NULL,
    ticket_hash text NOT NULL UNIQUE CHECK (ticket_hash ~ '^[0-9a-f]{64}$'),
    csrf_token text NOT NULL,
    expires_at timestamptz NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    invalidated_at timestamptz,
    invalidation_reason text,
    decided_at timestamptz
);
CREATE INDEX IF NOT EXISTS approval_tickets_approver
    ON email.approval_tickets (approver_id, created_at DESC);

GRANT SELECT, INSERT, UPDATE, DELETE ON email.approval_tokens TO egx_workflows, egx_audit;
GRANT SELECT, INSERT, UPDATE, DELETE ON email.approver_totp_credentials TO egx_workflows, egx_audit;
GRANT SELECT, INSERT, UPDATE, DELETE ON email.approval_tickets TO egx_workflows, egx_audit;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_workflows;
