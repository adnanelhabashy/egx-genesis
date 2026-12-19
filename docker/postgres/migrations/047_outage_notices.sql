-- Outage Notice (ADR-0033, issue #111): an Admin records an audited period when EGX Genesis
-- was unavailable. applications.outage_notices is a platform catalog (an Admin has no single
-- Application scope), so like applications.applications it is grant-isolated without RLS.
-- workflows.deadline_extensions records each extended Human Task once, under RLS, so a retry
-- after a crash never extends a Due Time twice. Idempotent; applied by egx_migrator (#221).

CREATE TABLE IF NOT EXISTS applications.outage_notices (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    scope_application_id uuid,
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL,
    reason text NOT NULL CHECK (length(btrim(reason)) > 0),
    state text NOT NULL DEFAULT 'Open' CHECK (state IN ('Open', 'Closed')),
    created_by uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    closed_by uuid,
    closed_at timestamptz,
    CHECK (ends_at > starts_at)
);
CREATE INDEX IF NOT EXISTS outage_notices_ends_at
    ON applications.outage_notices (ends_at DESC);

CREATE TABLE IF NOT EXISTS workflows.deadline_extensions (
    notice_id uuid NOT NULL,
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    old_due_at timestamptz NOT NULL,
    new_due_at timestamptz NOT NULL,
    extended_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (notice_id, application_id, human_task_id)
);

ALTER TABLE workflows.deadline_extensions ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.deadline_extensions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON workflows.deadline_extensions;
CREATE POLICY isolation ON workflows.deadline_extensions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE ON applications.outage_notices TO egx_applications;
GRANT USAGE ON SCHEMA applications TO egx_workflows;
GRANT SELECT ON applications.outage_notices TO egx_workflows;
GRANT SELECT, INSERT ON workflows.deadline_extensions TO egx_workflows;
