-- A Human Task step owns its Form Version, its Business Record and the outcomes it allows
-- (issue #176, ADR-0013). The Form Version is the one pinned by the Workflow Instance's
-- Release, so a later Release never changes an open step. Table-level grants cover the new
-- columns; the index finds the step that owns a Record (record_in_workflow, #176).
ALTER TABLE workflows.human_tasks
    ADD COLUMN IF NOT EXISTS form_key text,
    ADD COLUMN IF NOT EXISTS form_version integer,
    ADD COLUMN IF NOT EXISTS record_id uuid,
    ADD COLUMN IF NOT EXISTS allowed_outcomes text[] NOT NULL DEFAULT '{}';
CREATE INDEX IF NOT EXISTS human_tasks_application_record
    ON workflows.human_tasks (application_id, record_id);
