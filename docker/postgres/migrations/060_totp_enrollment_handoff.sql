-- T16 Email Approval enrollment (ADR-0061): Admin-assisted enrollment hands the approver a
-- one-time code, never the TOTP seed. The approver generates the seed on their own device and
-- confirms possession through the handoff; the admin cannot confirm for them. The handoff code
-- is stored hash-only, expires, and is bound to the Application host it was initiated for.

ALTER TABLE email.approver_totp_credentials
    ADD COLUMN IF NOT EXISTS handoff_hash text,
    ADD COLUMN IF NOT EXISTS handoff_expires_at timestamptz,
    ADD COLUMN IF NOT EXISTS handoff_admin_id uuid,
    ADD COLUMN IF NOT EXISTS handoff_application_id uuid;

CREATE INDEX IF NOT EXISTS approver_totp_credentials_handoff
    ON email.approver_totp_credentials (handoff_hash)
    WHERE handoff_hash IS NOT NULL;
