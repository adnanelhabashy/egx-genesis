-- Keycloak account status is platform data, not Application data: there is no
-- application_id to isolate on, so this table takes no RLS policy (the
-- applications registry has the same shape). Only egx_access reads it.
CREATE TABLE IF NOT EXISTS access.user_status_cache (
    user_id uuid PRIMARY KEY,
    enabled boolean NOT NULL,
    application_roles_hash text NOT NULL,
    checked_at timestamptz NOT NULL
);

GRANT SELECT, INSERT, UPDATE, DELETE ON access.user_status_cache TO egx_access;
