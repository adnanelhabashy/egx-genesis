-- Per-module schemas and roles (ADR-0001, issue #55): each module owns its PostgreSQL
-- schema and holds no grant on any other module's schema, so only the Records role can
-- ever reach Business Records tables. Passwords are throwaway dev-only values (ADR-0039).
-- Idempotent; applied by ModuleSchemaGrantTests and reused by provisioning later.

DO $$
DECLARE
    module text;
BEGIN
    FOREACH module IN ARRAY ARRAY['applications', 'access', 'records', 'workflows', 'rules',
                                  'integrations', 'endpoints', 'audit']
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_' || module) THEN
            EXECUTE format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS',
                           'egx_' || module, 'egx-' || module || '-dev-only');
        END IF;
        EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', current_database(), 'egx_' || module);
    END LOOP;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_migrator') THEN
        CREATE ROLE egx_migrator NOLOGIN;
    END IF;
END $$;

CREATE SCHEMA IF NOT EXISTS applications AUTHORIZATION egx_applications;
CREATE SCHEMA IF NOT EXISTS access AUTHORIZATION egx_access;
CREATE SCHEMA IF NOT EXISTS records AUTHORIZATION egx_records;
CREATE SCHEMA IF NOT EXISTS workflows AUTHORIZATION egx_workflows;
CREATE SCHEMA IF NOT EXISTS rules AUTHORIZATION egx_rules;
CREATE SCHEMA IF NOT EXISTS integrations AUTHORIZATION egx_integrations;
CREATE SCHEMA IF NOT EXISTS endpoints AUTHORIZATION egx_endpoints;
CREATE SCHEMA IF NOT EXISTS audit AUTHORIZATION egx_audit;
