-- Platform-enforced Partner scoping (ADR-0022, issue #77): every Business Record and
-- Human Task carries its Partner Owner; the RESTRICTIVE partner_scope policy denies any
-- connection that has not declared app.partner_mode ('internal' or 'partner').
CREATE TABLE IF NOT EXISTS access.partners (
    id uuid PRIMARY KEY,
    key text NOT NULL UNIQUE,
    name text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS access.partner_users (
    user_id uuid PRIMARY KEY,
    partner_id uuid NOT NULL REFERENCES access.partners (id) ON DELETE RESTRICT
);

ALTER TABLE records.business_records ADD COLUMN IF NOT EXISTS partner_owner_id uuid;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS partner_owner_id uuid;
ALTER TABLE access.application_roles ADD COLUMN IF NOT EXISTS cross_partner boolean NOT NULL DEFAULT false;

GRANT SELECT, INSERT, UPDATE, DELETE ON access.partners, access.partner_users TO egx_access;

ALTER TABLE access.partners ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.partners FORCE ROW LEVEL SECURITY;
ALTER TABLE access.partner_users ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.partner_users FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS own_user ON access.partner_users;
CREATE POLICY own_user ON access.partner_users FOR SELECT
    USING (user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid);

DROP POLICY IF EXISTS own_partner ON access.partners;
CREATE POLICY own_partner ON access.partners FOR SELECT
    USING (id = (SELECT partner_id FROM access.partner_users
                 WHERE user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid));

-- Partner administration (#78-a) manages its own Partner under SET LOCAL app.partner_id;
-- the Admin create-Partner route and the review worker set app.partner_admin_worker = 'on'.
DROP POLICY IF EXISTS partner_admin_access ON access.partners;
CREATE POLICY partner_admin_access ON access.partners
    USING (id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid
           OR current_setting('app.partner_admin_worker', true) = 'on')
    WITH CHECK (id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid
           OR current_setting('app.partner_admin_worker', true) = 'on');

DROP POLICY IF EXISTS partner_admin_users ON access.partner_users;
CREATE POLICY partner_admin_users ON access.partner_users
    USING (partner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid
           OR current_setting('app.partner_admin_worker', true) = 'on')
    WITH CHECK (partner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid
           OR current_setting('app.partner_admin_worker', true) = 'on');

DROP POLICY IF EXISTS partner_scope ON records.business_records;
CREATE POLICY partner_scope ON records.business_records AS RESTRICTIVE
    USING (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid))
    WITH CHECK (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid));

DROP POLICY IF EXISTS partner_scope ON workflows.human_tasks;
CREATE POLICY partner_scope ON workflows.human_tasks AS RESTRICTIVE
    USING (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid))
    WITH CHECK (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid));
