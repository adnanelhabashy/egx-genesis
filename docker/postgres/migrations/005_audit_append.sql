-- Single append path for shared-transaction callers (ADR-0053, issue #220).
-- Module roles call audit.append under SET LOCAL ROLE; only egx_audit (the standalone
-- login/logout writer) keeps direct INSERT on audit.audit_records.
CREATE OR REPLACE FUNCTION audit.append(
    p_event_type text, p_actor text, p_details jsonb)
RETURNS bigint
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    appended_seq bigint;
BEGIN
    INSERT INTO audit.audit_records (event_type, actor, details)
    VALUES (p_event_type, p_actor, p_details)
    RETURNING seq INTO appended_seq;
    RETURN appended_seq;
END $$;

REVOKE ALL ON FUNCTION audit.append(text, text, jsonb) FROM PUBLIC;
GRANT USAGE ON SCHEMA audit TO egx_applications, egx_access, egx_records, egx_workflows,
    egx_rules, egx_integrations, egx_endpoints;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb)
    TO egx_applications, egx_access, egx_records, egx_workflows,
       egx_rules, egx_integrations, egx_endpoints;

-- Lock first, then take the wall-clock time so occurred_at is monotonic with seq.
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
    NEW.occurred_at := clock_timestamp();
    NEW.seq := nextval(pg_get_serial_sequence('audit.audit_records', 'seq'));
    SELECT hash INTO last_hash FROM audit.audit_records ORDER BY seq DESC LIMIT 1;
    NEW.prev_hash := last_hash;
    NEW.hash := audit.record_hash(last_hash, NEW.seq, NEW.occurred_at,
                                  NEW.event_type, NEW.actor, NEW.details);
    RETURN NEW;
END $$;
