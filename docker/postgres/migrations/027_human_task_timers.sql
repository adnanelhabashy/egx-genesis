-- Optional Due Times, reminders and escalation (ADR-0034, issue #83). All three settings are
-- off unless the Creator configures them; a task with no Due Time writes no timer row.
-- The timer worker runs as egx_workflows and claims due rows only while it declares
-- app.timer_worker = 'on', so ordinary Application-scoped calls still see their own rows only.
-- Idempotent; applied by the versioned migration runner (issue #221).

ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS due_at timestamptz;
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS reminder_offsets_minutes integer[];
ALTER TABLE workflows.human_tasks ADD COLUMN IF NOT EXISTS escalation_after_minutes integer;

CREATE TABLE IF NOT EXISTS workflows.human_task_timers (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    kind text NOT NULL CHECK (kind IN ('reminder', 'escalation')),
    fire_at timestamptz NOT NULL,
    sent_at timestamptz,
    UNIQUE (human_task_id, kind, fire_at),
    FOREIGN KEY (application_id, human_task_id)
        REFERENCES workflows.human_tasks (application_id, id)
);
-- The worker's only scan: unsent timers in fire order, never the sent history.
CREATE INDEX IF NOT EXISTS human_task_timers_due
    ON workflows.human_task_timers (fire_at) WHERE sent_at IS NULL;

ALTER TABLE workflows.human_task_timers ENABLE ROW LEVEL SECURITY;
ALTER TABLE workflows.human_task_timers FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON workflows.human_task_timers;
CREATE POLICY isolation ON workflows.human_task_timers
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

DROP POLICY IF EXISTS worker_claim ON workflows.human_task_timers;
CREATE POLICY worker_claim ON workflows.human_task_timers FOR UPDATE
    USING (current_setting('app.timer_worker', true) = 'on')
    WITH CHECK (current_setting('app.timer_worker', true) = 'on');
DROP POLICY IF EXISTS worker_claim_read ON workflows.human_task_timers;
CREATE POLICY worker_claim_read ON workflows.human_task_timers FOR SELECT
    USING (current_setting('app.timer_worker', true) = 'on');

-- The worker also reads and escalates the parent human_tasks row without an Application
-- scope. The RESTRICTIVE partner_scope policy (issue #77) still applies.
DROP POLICY IF EXISTS timer_worker ON workflows.human_tasks;
CREATE POLICY timer_worker ON workflows.human_tasks
    USING (current_setting('app.timer_worker', true) = 'on')
    WITH CHECK (current_setting('app.timer_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE, DELETE ON workflows.human_task_timers TO egx_workflows;
