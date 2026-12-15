-- Service Identities (ADR-0032, issue #89): internal EGX systems authenticate as a Keycloak
-- client and call only the Endpoints they are granted; they never act on Human Tasks and are
-- never issued to Partners. service_identities is a platform catalog; service_grants is
-- Application data isolated by app.application_id. Idempotent; applied by egx_migrator.

CREATE TABLE access.service_identities (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    key text NOT NULL UNIQUE,
    name text NOT NULL,
    client_id text NOT NULL UNIQUE,
    partner_id uuid REFERENCES access.partners (id),
    internal boolean NOT NULL DEFAULT false,
    created_at timestamptz NOT NULL DEFAULT now()
);

INSERT INTO access.service_identities (key, name, client_id, internal)
VALUES ('platform-internal', 'Platform internal', 'platform-internal', true)
ON CONFLICT (key) DO NOTHING;

ALTER TABLE access.service_identities ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.service_identities FORCE ROW LEVEL SECURITY;

-- Platform catalog, like applications.applications: readable in any scope by its owning
-- module, and readable by the endpoint runtime. Not Application data, so no app filter.
DROP POLICY IF EXISTS platform_catalog ON access.service_identities;
CREATE POLICY platform_catalog ON access.service_identities TO egx_access
    USING (true) WITH CHECK (true);
DROP POLICY IF EXISTS platform_catalog_read ON access.service_identities;
CREATE POLICY platform_catalog_read ON access.service_identities FOR SELECT TO egx_endpoints
    USING (true);

CREATE TABLE access.service_grants (
    service_id uuid NOT NULL REFERENCES access.service_identities (id) ON DELETE CASCADE,
    application_id uuid NOT NULL,
    endpoint_key text NOT NULL,
    cross_partner boolean NOT NULL DEFAULT false,
    PRIMARY KEY (service_id, application_id, endpoint_key)
);

CREATE OR REPLACE FUNCTION access.reject_internal_grant() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM access.service_identities s
               WHERE s.id = NEW.service_id AND s.internal) THEN
        RAISE EXCEPTION 'internal identity cannot hold grants';
    END IF;
    RETURN NEW;
END $$;

CREATE TRIGGER service_grants_no_internal
    BEFORE INSERT OR UPDATE ON access.service_grants
    FOR EACH ROW EXECUTE FUNCTION access.reject_internal_grant();

ALTER TABLE access.service_grants ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.service_grants FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS isolation ON access.service_grants;
CREATE POLICY isolation ON access.service_grants
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON access.service_identities, access.service_grants TO egx_access;
GRANT USAGE ON SCHEMA access TO egx_endpoints;
GRANT SELECT ON access.service_identities, access.service_grants TO egx_endpoints;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_endpoints;
