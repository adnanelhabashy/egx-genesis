-- Email designer (T11, user decision 2026-12-31; ADR-0037 amendment recorded in ADR-0061):
-- Admins compose the Email Approval layout from fixed blocks. email_designs is a platform
-- catalog like applications.outage_notices: grant-isolated without RLS. email_deliveries holds
-- the rendered approval email AES-256-GCM-encrypted (key by reference from the secret store)
-- and is wiped (html/text/url set NULL) in the same transaction that marks it Sent, so the
-- single-use token URL never persists in clear text. The email schema itself is created by
-- docker/postgres/bootstrap.sql. Idempotent; applied by egx_migrator.

CREATE TABLE IF NOT EXISTS email.email_designs (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    version integer NOT NULL DEFAULT 1,
    status text NOT NULL DEFAULT 'Draft' CHECK (status IN ('Draft', 'Published')),
    document jsonb NOT NULL,
    updated_by uuid NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS email_designs_status ON email.email_designs (status, updated_at DESC);
CREATE UNIQUE INDEX IF NOT EXISTS email_designs_one_per_status ON email.email_designs (status);

CREATE TABLE IF NOT EXISTS email.email_deliveries (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    user_id uuid NOT NULL,
    language text NOT NULL CHECK (language IN ('ar', 'en')),
    html_cipher text,
    text_cipher text,
    url_cipher text,
    images_cipher text,
    state text NOT NULL DEFAULT 'Pending' CHECK (state IN ('Pending', 'Sent', 'Failed')),
    attempts integer NOT NULL DEFAULT 0,
    created_at timestamptz NOT NULL DEFAULT now(),
    sent_at timestamptz
);

GRANT SELECT, INSERT, UPDATE ON email.email_designs TO egx_audit;
GRANT SELECT, INSERT, UPDATE ON email.email_deliveries TO egx_audit;
-- T9 enqueues the approval delivery inside the workflow task's transaction (ADR-0053).
GRANT INSERT ON email.email_deliveries TO egx_workflows;
GRANT SELECT ON email.email_deliveries TO egx_workflows;
GRANT USAGE ON SCHEMA email TO egx_audit, egx_workflows;
