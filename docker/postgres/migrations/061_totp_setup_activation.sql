-- T23 (ADR-0061): Admin-assisted enrollment is a two-party flow. The Admin starts a pending
-- enrollment and the system emails a single-use, expiring setup link to the approver's
-- registered directory email; the Admin never receives the link, seed or confirmation code.
-- The approver generates the seed locally, confirms it, and receives a short confirmation
-- code; the sealed seed stays pending until the Admin activates it by entering that code
-- after phone confirmation. Neither mailbox access alone nor the Admin alone makes the
-- approver eligible. Idempotent; applied by egx_migrator.

ALTER TABLE email.approver_totp_credentials
    ADD COLUMN IF NOT EXISTS setup_hash text,
    ADD COLUMN IF NOT EXISTS setup_expires_at timestamptz,
    ADD COLUMN IF NOT EXISTS setup_admin_id uuid,
    ADD COLUMN IF NOT EXISTS setup_application_id uuid,
    ADD COLUMN IF NOT EXISTS pending_secret_cipher text,
    ADD COLUMN IF NOT EXISTS activation_code_hash text,
    ADD COLUMN IF NOT EXISTS activation_expires_at timestamptz;

CREATE INDEX IF NOT EXISTS approver_totp_credentials_setup
    ON email.approver_totp_credentials (setup_hash)
    WHERE setup_hash IS NOT NULL;

-- Enrollment setup emails share the existing sealed delivery/outbox pipeline. purpose
-- separates them from approval links; setup_revision binds a queued link to one enrollment
-- attempt so a re-start cannot deliver an older setup link.
ALTER TABLE email.email_deliveries
    ADD COLUMN IF NOT EXISTS purpose text NOT NULL DEFAULT 'approval',
    ADD COLUMN IF NOT EXISTS setup_revision integer;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'email_deliveries_purpose'
          AND conrelid = 'email.email_deliveries'::regclass
    ) THEN
        ALTER TABLE email.email_deliveries
            ADD CONSTRAINT email_deliveries_purpose
            CHECK (purpose IN ('approval', 'enrollment'));
    END IF;
END $$;
