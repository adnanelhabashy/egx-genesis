-- Tamper-evident audit (ADR-0023, issue #58): an insert-only, hash-chained audit trail.
-- The runtime writer role (egx_audit) holds INSERT and nothing else; reads go through the
-- separate egx_audit_reader role (verification job, forwarder, later the history screens).
-- Each row's hash covers the previous row's hash, so any edit or deletion breaks the chain
-- and is caught by audit.verify_chain(). Known limit: deleting the TAIL of the chain leaves
-- no broken link; the continuously forwarded external copy is what reveals truncation
-- (ADR-0023's reason for existing).
-- Idempotent; applied by the test fixtures and reused by provisioning later.

CREATE EXTENSION IF NOT EXISTS pgcrypto;

-- Same PostgreSQL 19 rule as shared-tables.sql: the migrator joins the schema-owning
-- module role to create (and index) tables in the audit schema.
GRANT egx_audit TO egx_migrator;

-- The reader role serves the verification job and the forwarder; like every runtime
-- role it is NOBYPASSRLS and owns nothing.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_audit_reader') THEN
        CREATE ROLE egx_audit_reader LOGIN PASSWORD 'egx-audit-reader-dev-only' NOBYPASSRLS;
    END IF;
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO egx_audit_reader', current_database());
END $$;

SET ROLE egx_migrator;

CREATE TABLE IF NOT EXISTS audit.audit_records (
    seq         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    occurred_at timestamptz NOT NULL DEFAULT now(),
    event_type  text NOT NULL,
    actor       text NOT NULL,
    details     jsonb NOT NULL DEFAULT '{}'::jsonb,
    prev_hash   bytea,
    hash        bytea NOT NULL
);

-- The one canonical hash recipe, shared by the insert trigger and the verifier so the
-- two can never drift apart. occurred_at enters as integer microseconds since the epoch:
-- exact in both directions, unlike a formatted timestamp.
CREATE OR REPLACE FUNCTION audit.record_hash(
    p_prev bytea, p_seq bigint, p_occurred_at timestamptz,
    p_event_type text, p_actor text, p_details jsonb)
RETURNS bytea
LANGUAGE sql IMMUTABLE
SET search_path = pg_catalog
AS $$
    -- A JSON array keeps field boundaries unambiguous: text cannot move between fields.
    SELECT public.digest(
        jsonb_build_array(encode(p_prev, 'hex'), p_seq,
                          (extract(epoch from p_occurred_at) * 1000000)::bigint,
                          p_event_type, p_actor, p_details)::text,
        'sha256')
$$;

-- Chains every inserted row to its predecessor. SECURITY DEFINER (owner: egx_migrator)
-- because the writer role may not SELECT the table it appends to. The advisory lock
-- serializes concurrent inserters so the chain stays linear. seq is drawn under the lock:
-- the identity default runs before the trigger, so a seq taken earlier could commit after
-- a higher one, misordering the chain and letting the forwarder's seq cursor skip it.
CREATE OR REPLACE FUNCTION audit.chain_insert()
RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    last_hash bytea;
BEGIN
    PERFORM pg_advisory_xact_lock(580001);
    NEW.seq := nextval(pg_get_serial_sequence('audit.audit_records', 'seq'));
    SELECT hash INTO last_hash FROM audit.audit_records ORDER BY seq DESC LIMIT 1;
    NEW.prev_hash := last_hash;
    NEW.hash := audit.record_hash(last_hash, NEW.seq, NEW.occurred_at,
                                  NEW.event_type, NEW.actor, NEW.details);
    RETURN NEW;
END $$;

-- Recomputes the whole chain; returns one row per break. An edited row fails its own
-- hash; a deleted row surfaces as a broken link at the next surviving row.
CREATE OR REPLACE FUNCTION audit.verify_chain()
RETURNS TABLE (broken_seq bigint, reason text)
LANGUAGE plpgsql STABLE
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    r record;
    expected_prev bytea := NULL;
BEGIN
    FOR r IN SELECT * FROM audit.audit_records ORDER BY seq LOOP
        IF r.prev_hash IS DISTINCT FROM expected_prev THEN
            broken_seq := r.seq; reason := 'chain-link'; RETURN NEXT;
        END IF;
        IF r.hash <> audit.record_hash(r.prev_hash, r.seq, r.occurred_at,
                                       r.event_type, r.actor, r.details) THEN
            broken_seq := r.seq; reason := 'hash-mismatch'; RETURN NEXT;
        END IF;
        expected_prev := r.hash;
    END LOOP;
END $$;

RESET ROLE;

DROP TRIGGER IF EXISTS chain_insert ON audit.audit_records;
CREATE TRIGGER chain_insert BEFORE INSERT ON audit.audit_records
    FOR EACH ROW EXECUTE FUNCTION audit.chain_insert();

-- The runtime writer appends and nothing more: no SELECT, no UPDATE, no DELETE.
GRANT INSERT ON audit.audit_records TO egx_audit;

-- The reader verifies and forwards; it cannot write.
GRANT USAGE ON SCHEMA audit TO egx_audit_reader;
GRANT SELECT ON audit.audit_records TO egx_audit_reader;

-- Function EXECUTE is PUBLIC by default; tighten to exactly the roles that need it.
REVOKE EXECUTE ON FUNCTION audit.record_hash(bytea, bigint, timestamptz, text, text, jsonb) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION audit.chain_insert() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION audit.verify_chain() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.verify_chain() TO egx_audit_reader;
