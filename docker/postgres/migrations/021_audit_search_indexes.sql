-- Audit search (#240): the Admin searches audit.audit_records by time, event, actor and
-- Application id, always newest first. details->>'application' holds the Application id
-- (uuid) as text, never the slug (that is application_slug). Idempotent; the runner applies
-- it as egx_migrator, which owns the audit schema.
CREATE INDEX IF NOT EXISTS audit_records_occurred_at_idx ON audit.audit_records (occurred_at);
CREATE INDEX IF NOT EXISTS audit_records_event_seq_idx ON audit.audit_records (event_type, seq);
CREATE INDEX IF NOT EXISTS audit_records_actor_seq_idx ON audit.audit_records (actor, seq);
CREATE INDEX IF NOT EXISTS audit_records_app_seq_idx ON audit.audit_records ((details->>'application'), seq);
