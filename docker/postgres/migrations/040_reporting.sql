-- Reports (#118, ADR-0051): egx_reporting appends report.run in the same transaction as its
-- Reporting View query on the dedicated read-only reporting login (ADR-0053).
GRANT USAGE ON SCHEMA audit TO egx_reporting;
GRANT EXECUTE ON FUNCTION audit.append(text, text, jsonb) TO egx_reporting;
