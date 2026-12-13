-- Notifications and the general outbox (ADR-0037, issue #82): an action writes its
-- notification into the same transaction as the action itself (ADR-0053), the relay
-- worker delivers it and inserts the in-app row, and a dedup key makes a replayed action
-- deliver once. Emails carry a short localised message and a relative link, never business
-- content (ADR-0037).
-- Idempotent; applied by the versioned migration runner (issue #221).

CREATE TABLE IF NOT EXISTS audit.outbox_messages (
    id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    application_id uuid NOT NULL,
    kind           text NOT NULL,
    dedup_key      text,
    payload        jsonb NOT NULL,
    state          text NOT NULL DEFAULT 'Pending'
                   CHECK (state IN ('Pending', 'Claimed', 'Sent', 'Failed')),
    attempts       integer NOT NULL DEFAULT 0,
    claimed_at     timestamptz,
    created_at     timestamptz NOT NULL DEFAULT now(),
    sent_at        timestamptz
);
CREATE UNIQUE INDEX IF NOT EXISTS outbox_messages_kind_dedup
    ON audit.outbox_messages (application_id, kind, dedup_key)
    WHERE dedup_key IS NOT NULL;

CREATE TABLE IF NOT EXISTS audit.notifications (
    id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    application_id    uuid NOT NULL,
    user_id           uuid NOT NULL,
    outbox_message_id uuid NOT NULL UNIQUE REFERENCES audit.outbox_messages (id),
    kind              text NOT NULL,
    message_ar        text NOT NULL,
    message_en        text NOT NULL,
    link              text NOT NULL,
    created_at        timestamptz NOT NULL DEFAULT now(),
    read_at           timestamptz
);
CREATE INDEX IF NOT EXISTS notifications_user_created
    ON audit.notifications (user_id, created_at DESC);

ALTER TABLE audit.outbox_messages ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.outbox_messages FORCE ROW LEVEL SECURITY;
ALTER TABLE audit.notifications ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit.notifications FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON audit.outbox_messages;
CREATE POLICY isolation ON audit.outbox_messages
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The relay worker claims and acknowledges across Applications, deliberately and only
-- when no Application is declared; application-scoped calls still see their own rows.
DROP POLICY IF EXISTS outbox_worker ON audit.outbox_messages;
CREATE POLICY outbox_worker ON audit.outbox_messages
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND current_setting('app.outbox_worker', true) = 'on')
    WITH CHECK (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND current_setting('app.outbox_worker', true) = 'on');

DROP POLICY IF EXISTS isolation ON audit.notifications;
CREATE POLICY isolation ON audit.notifications
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- The bell list (#177): without an Application scope a user sees only their own rows.
DROP POLICY IF EXISTS user_inbox ON audit.notifications;
CREATE POLICY user_inbox ON audit.notifications FOR SELECT
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid);

-- The user marks their own notification read without an Application scope.
DROP POLICY IF EXISTS user_mark_read ON audit.notifications;
CREATE POLICY user_mark_read ON audit.notifications FOR UPDATE
    USING (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid)
    WITH CHECK (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid);

-- The worker inserts the in-app row it just sent; no Application scope is declared.
DROP POLICY IF EXISTS outbox_worker ON audit.notifications;
CREATE POLICY outbox_worker ON audit.notifications FOR INSERT
    WITH CHECK (NULLIF(current_setting('app.application_id', true), '') IS NULL
           AND current_setting('app.outbox_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE ON audit.outbox_messages TO egx_audit;
GRANT SELECT, INSERT, UPDATE ON audit.notifications TO egx_audit;

-- The single write path into the outbox (ADR-0053): a module role's shared transaction
-- calls this SECURITY DEFINER function, which reads the ambient Application scope and never
-- makes the shared login egx_audit. A replayed action with the same dedup key is a no-op.
CREATE OR REPLACE FUNCTION audit.enqueue_outbox(p_kind text, p_payload jsonb, p_dedup_key text)
RETURNS void
LANGUAGE sql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
    INSERT INTO audit.outbox_messages (application_id, kind, dedup_key, payload)
    VALUES ((SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid,
            p_kind, p_dedup_key, p_payload)
    ON CONFLICT DO NOTHING
$$;

REVOKE ALL ON FUNCTION audit.enqueue_outbox(text, jsonb, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.enqueue_outbox(text, jsonb, text)
    TO egx_applications, egx_access, egx_records, egx_workflows,
       egx_rules, egx_integrations, egx_endpoints;
