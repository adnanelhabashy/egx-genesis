-- Run once per database as a DBA. Passwords are supplied by psql variables and are
-- stored as SCRAM verifiers; existing login passwords are deliberately left unchanged.
SET password_encryption = 'scram-sha-256';

SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_applications', :'applications_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_applications') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_access', :'access_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_access') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_records', :'records_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_records') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_workflows', :'workflows_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_workflows') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_rules', :'rules_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_rules') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_integrations', :'integrations_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_integrations') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_endpoints', :'endpoints_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_endpoints') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOBYPASSRLS', 'egx_audit', :'audit_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_audit') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOINHERIT NOBYPASSRLS', 'egx_deploy', :'deploy_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_deploy') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOINHERIT NOBYPASSRLS', 'egx_app', :'app_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_app') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOINHERIT NOBYPASSRLS', 'egx_ddl', :'ddl_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_ddl') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOINHERIT NOBYPASSRLS', 'egx_reporting', :'reporting_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_reporting') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOINHERIT NOBYPASSRLS', 'egx_audit_reader', :'audit_reader_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_audit_reader') \gexec
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOINHERIT NOBYPASSRLS', 'egx_retention', :'retention_verifier')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_retention') \gexec

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_migrator') THEN
        CREATE ROLE egx_migrator NOLOGIN INHERIT NOBYPASSRLS;
    END IF;
END $$;

ALTER ROLE egx_applications LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_access LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_records LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_workflows LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_rules LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_integrations LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_endpoints LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_audit LOGIN INHERIT NOBYPASSRLS;
ALTER ROLE egx_deploy LOGIN NOINHERIT NOBYPASSRLS;
ALTER ROLE egx_app LOGIN NOINHERIT NOBYPASSRLS;
ALTER ROLE egx_ddl LOGIN NOINHERIT NOBYPASSRLS;
ALTER ROLE egx_reporting LOGIN NOINHERIT NOBYPASSRLS;
ALTER ROLE egx_audit_reader LOGIN NOINHERIT NOBYPASSRLS;
ALTER ROLE egx_retention LOGIN NOINHERIT NOBYPASSRLS;
ALTER ROLE egx_migrator NOLOGIN INHERIT NOBYPASSRLS;

GRANT egx_applications, egx_access, egx_records, egx_workflows, egx_rules,
      egx_integrations, egx_endpoints, egx_audit
  TO egx_migrator WITH INHERIT TRUE, SET TRUE;
GRANT egx_migrator TO egx_deploy WITH INHERIT FALSE, SET TRUE;
GRANT egx_applications, egx_access, egx_records, egx_workflows, egx_rules,
      egx_integrations, egx_endpoints
  TO egx_app WITH INHERIT FALSE, SET TRUE;
REVOKE egx_audit, egx_migrator FROM egx_app;
REVOKE egx_applications, egx_access, egx_records, egx_workflows, egx_rules,
       egx_integrations, egx_endpoints, egx_audit, egx_migrator FROM egx_ddl;

CREATE EXTENSION IF NOT EXISTS pgcrypto;

CREATE SCHEMA IF NOT EXISTS applications AUTHORIZATION egx_applications;
CREATE SCHEMA IF NOT EXISTS access AUTHORIZATION egx_access;
CREATE SCHEMA IF NOT EXISTS records AUTHORIZATION egx_records;
CREATE SCHEMA IF NOT EXISTS workflows AUTHORIZATION egx_workflows;
CREATE SCHEMA IF NOT EXISTS rules AUTHORIZATION egx_rules;
CREATE SCHEMA IF NOT EXISTS integrations AUTHORIZATION egx_integrations;
CREATE SCHEMA IF NOT EXISTS endpoints AUTHORIZATION egx_endpoints;
CREATE SCHEMA IF NOT EXISTS platform AUTHORIZATION egx_migrator;
CREATE SCHEMA IF NOT EXISTS reports AUTHORIZATION egx_ddl;
CREATE SCHEMA IF NOT EXISTS audit AUTHORIZATION egx_migrator;
ALTER SCHEMA audit OWNER TO egx_migrator;
-- Email Approval designer/outbox schema (ADR-0061): owned by egx_migrator so its migrations
-- can grant table/schema privileges (egx_ddl must not own it; revision 062).
CREATE SCHEMA IF NOT EXISTS email AUTHORIZATION egx_migrator;
ALTER SCHEMA email OWNER TO egx_migrator;
GRANT USAGE ON SCHEMA email TO egx_audit, egx_workflows;

GRANT USAGE ON SCHEMA audit TO egx_audit, egx_audit_reader, egx_applications,
    egx_access, egx_records, egx_workflows, egx_rules, egx_integrations, egx_endpoints;
-- The idempotency retention login deletes expired rows in every Application (#87).
GRANT USAGE ON SCHEMA endpoints TO egx_retention;
SELECT format('GRANT CREATE ON DATABASE %I TO egx_ddl', current_database()) \gexec
GRANT USAGE ON SCHEMA records TO egx_ddl;

DO $$
DECLARE
    login text;
BEGIN
    FOREACH login IN ARRAY ARRAY['applications', 'access', 'records', 'workflows', 'rules',
                                 'integrations', 'endpoints', 'audit', 'deploy', 'app', 'ddl',
                                 'reporting', 'audit_reader', 'retention']
    LOOP
        EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', current_database(), 'egx_' || login);
    END LOOP;
END $$;
