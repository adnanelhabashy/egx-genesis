ALTER TABLE audit.audit_records OWNER TO egx_migrator;

CREATE OR REPLACE FUNCTION audit.reject_mutation()
RETURNS trigger LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    RAISE EXCEPTION 'audit.audit_records is append-only' USING ERRCODE = '42501';
END $$;

DROP TRIGGER IF EXISTS reject_mutation ON audit.audit_records;
CREATE TRIGGER reject_mutation
    BEFORE UPDATE OR DELETE OR TRUNCATE ON audit.audit_records
    FOR EACH STATEMENT EXECUTE FUNCTION audit.reject_mutation();

CREATE OR REPLACE FUNCTION audit.verify_chain(p_external_head bytea)
RETURNS TABLE (broken_seq bigint, reason text)
LANGUAGE plpgsql STABLE
SECURITY DEFINER
SET search_path = pg_catalog
AS $$
DECLARE
    r record;
    last_hash bytea;
BEGIN
    FOR r IN SELECT * FROM audit.verify_chain() LOOP
        broken_seq := r.broken_seq; reason := r.reason; RETURN NEXT;
    END LOOP;
    SELECT hash INTO last_hash FROM audit.audit_records ORDER BY seq DESC LIMIT 1;
    IF last_hash IS DISTINCT FROM p_external_head THEN
        broken_seq := NULL; reason := 'external-head'; RETURN NEXT;
    END IF;
END $$;

REVOKE EXECUTE ON FUNCTION audit.reject_mutation() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION audit.verify_chain(bytea) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.verify_chain(bytea) TO egx_audit_reader;
