-- Per-user UI preferences (issue #180), scoped to the user's own subject id.
CREATE TABLE access.user_preferences (
    user_id uuid PRIMARY KEY,
    language text NOT NULL CHECK (language IN ('ar', 'en')),
    updated_at timestamptz NOT NULL DEFAULT now()
);

ALTER TABLE access.user_preferences OWNER TO egx_migrator;
ALTER TABLE access.user_preferences ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.user_preferences FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS user_own_row ON access.user_preferences;
CREATE POLICY user_own_row ON access.user_preferences TO egx_access
    USING (user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid)
    WITH CHECK (user_id = (SELECT NULLIF(current_setting('app.user_id', true), ''))::uuid);

REVOKE ALL ON access.user_preferences FROM PUBLIC;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.user_preferences TO egx_access;
