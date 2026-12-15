-- Personal API Tokens (ADR-0031, issue #244): opaque tokens stored only as SHA-256 hashes.
-- Owners manage their own tokens under Application + user scope; a read-only Admin check in
-- the Access module sets app.token_admin. Bearer lookup sets app.token_hash to the SHA-256
-- hex of the presented token, admitting only that one unguessable row without a prior scope.
CREATE TABLE IF NOT EXISTS access.personal_tokens (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    user_id uuid NOT NULL,
    name text NOT NULL,
    token_hash bytea NOT NULL UNIQUE,
    scopes text[] NOT NULL,
    application_roles_hash text NOT NULL DEFAULT '',
    last_used_at timestamptz,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz,
    created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS personal_tokens_owner
    ON access.personal_tokens (application_id, user_id, revoked_at);

ALTER TABLE access.personal_tokens OWNER TO egx_migrator;
ALTER TABLE access.personal_tokens ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.personal_tokens FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS own_tokens ON access.personal_tokens;
CREATE POLICY own_tokens ON access.personal_tokens TO egx_access
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid
           AND (user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid
                OR current_setting('app.token_admin', true) = 'on'))
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid
                AND (user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid
                     OR current_setting('app.token_admin', true) = 'on'));

DROP POLICY IF EXISTS token_lookup ON access.personal_tokens;
CREATE POLICY token_lookup ON access.personal_tokens TO egx_access
    USING (token_hash = decode(NULLIF(current_setting('app.token_hash', true), ''), 'hex'))
    WITH CHECK (token_hash = decode(NULLIF(current_setting('app.token_hash', true), ''), 'hex'));

-- Revocation is an UPDATE (revoked_at), so no DELETE grant.
GRANT SELECT, INSERT, UPDATE ON access.personal_tokens TO egx_access;
