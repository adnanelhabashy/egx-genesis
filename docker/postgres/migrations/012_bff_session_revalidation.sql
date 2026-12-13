ALTER TABLE access.bff_sessions
    ADD COLUMN IF NOT EXISTS sub text,
    ADD COLUMN IF NOT EXISTS sid text,
    ADD COLUMN IF NOT EXISTS checked_at timestamptz NOT NULL DEFAULT now(),
    ADD COLUMN IF NOT EXISTS last_seen_at timestamptz NOT NULL DEFAULT now();

CREATE INDEX IF NOT EXISTS bff_sessions_sid_idx ON access.bff_sessions (sid);
CREATE INDEX IF NOT EXISTS bff_sessions_sub_idx ON access.bff_sessions (sub);

DROP POLICY IF EXISTS bff_session_sid ON access.bff_sessions;
CREATE POLICY bff_session_sid ON access.bff_sessions TO egx_access
    USING (sid = (SELECT NULLIF(current_setting('app.bff_session_sid', true), '')))
    WITH CHECK (sid = (SELECT NULLIF(current_setting('app.bff_session_sid', true), '')));

DROP POLICY IF EXISTS bff_session_sub ON access.bff_sessions;
CREATE POLICY bff_session_sub ON access.bff_sessions TO egx_access
    USING (sub = (SELECT NULLIF(current_setting('app.bff_session_sub', true), '')))
    WITH CHECK (sub = (SELECT NULLIF(current_setting('app.bff_session_sub', true), '')));

DROP POLICY IF EXISTS bff_expired_select ON access.bff_sessions;
CREATE POLICY bff_expired_select ON access.bff_sessions FOR SELECT TO egx_migrator
    USING (expires_at <= (SELECT NULLIF(current_setting('app.bff_now', true), '')::timestamptz));
DROP POLICY IF EXISTS bff_expired_delete ON access.bff_sessions;
CREATE POLICY bff_expired_delete ON access.bff_sessions FOR DELETE TO egx_migrator
    USING (expires_at <= (SELECT NULLIF(current_setting('app.bff_now', true), '')::timestamptz));

-- The timestamptz overload must be created first: SQL-language functions are parsed at
-- creation, so the wrapper below fails on a fresh database otherwise.
CREATE OR REPLACE FUNCTION access.prune_expired_bff_sessions(p_now timestamptz) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted integer;
BEGIN
    PERFORM set_config('app.bff_now', p_now::text, true);
    DELETE FROM access.bff_sessions WHERE expires_at <= p_now;
    GET DIAGNOSTICS deleted = ROW_COUNT;
    RETURN deleted;
END
$$;

CREATE OR REPLACE FUNCTION access.prune_expired_bff_sessions() RETURNS void
    LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
    AS 'SELECT access.prune_expired_bff_sessions(now())';

REVOKE ALL ON FUNCTION access.prune_expired_bff_sessions() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION access.prune_expired_bff_sessions() TO egx_access;
REVOKE ALL ON FUNCTION access.prune_expired_bff_sessions(timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION access.prune_expired_bff_sessions(timestamptz) TO egx_access;
