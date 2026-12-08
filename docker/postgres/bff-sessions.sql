-- Apply after module-schemas.sql. The credentials for the Access runtime role
-- grant only table operations on these platform authentication sessions.
GRANT egx_access TO egx_migrator;

SET ROLE egx_migrator;

CREATE TABLE IF NOT EXISTS access.bff_sessions (
    key text PRIMARY KEY,
    ticket bytea NOT NULL,
    expires_at timestamptz NOT NULL
);

RESET ROLE;

-- Transfer ownership for databases first provisioned by the original BFF code.
ALTER TABLE access.bff_sessions OWNER TO egx_migrator;
ALTER TABLE access.bff_sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.bff_sessions FORCE ROW LEVEL SECURITY;

-- These platform authentication sessions are scoped by their opaque key.
DROP POLICY IF EXISTS bff_session_key ON access.bff_sessions;
CREATE POLICY bff_session_key ON access.bff_sessions TO egx_access
    USING (key = (SELECT NULLIF(current_setting('app.bff_session_key', true), '')))
    WITH CHECK (key = (SELECT NULLIF(current_setting('app.bff_session_key', true), '')));

DROP POLICY IF EXISTS bff_expired_select ON access.bff_sessions;
CREATE POLICY bff_expired_select ON access.bff_sessions FOR SELECT TO egx_migrator
    USING (expires_at <= now());
DROP POLICY IF EXISTS bff_expired_delete ON access.bff_sessions;
CREATE POLICY bff_expired_delete ON access.bff_sessions FOR DELETE TO egx_migrator
    USING (expires_at <= now());

SET ROLE egx_migrator;

CREATE OR REPLACE FUNCTION access.prune_expired_bff_sessions() RETURNS void
    LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS 'DELETE FROM access.bff_sessions WHERE expires_at <= now()';

RESET ROLE;

REVOKE ALL ON FUNCTION access.prune_expired_bff_sessions() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION access.prune_expired_bff_sessions() TO egx_access;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.bff_sessions TO egx_access;
