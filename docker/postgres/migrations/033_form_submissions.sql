-- Immutable Form Submissions and Submission Receipts (ADR-0029, issue #80).
-- A submission point freezes a numbered snapshot of the Business Record's data and
-- Attachments with a content hash; the runtime role may SELECT and INSERT only, so even
-- a module bug cannot rewrite an earlier Submission. The counter row allocates the next
-- per-Application Submission number in the same statement as the insert.
CREATE TABLE IF NOT EXISTS records.form_submissions (
    id uuid PRIMARY KEY,
    application_id uuid NOT NULL,
    partner_owner_id uuid,
    submission_no integer NOT NULL,
    record_id uuid NOT NULL,
    human_task_id uuid NOT NULL,
    form_key text NOT NULL,
    form_version integer NOT NULL,
    data jsonb NOT NULL,
    attachments jsonb NOT NULL DEFAULT '[]'::jsonb,
    content_sha256 text NOT NULL CHECK (content_sha256 ~ '^[0-9a-f]{64}$'),
    submitted_by text NOT NULL,
    submitted_at timestamptz NOT NULL DEFAULT now(),
    receipt_ref text NOT NULL,
    UNIQUE (application_id, submission_no),
    UNIQUE (application_id, receipt_ref),
    UNIQUE (application_id, human_task_id),
    FOREIGN KEY (application_id, human_task_id)
        REFERENCES workflows.human_tasks (application_id, id)
);
CREATE INDEX IF NOT EXISTS form_submissions_record
    ON records.form_submissions (application_id, record_id, submission_no);

CREATE TABLE IF NOT EXISTS records.submission_counters (
    application_id uuid PRIMARY KEY,
    last_no integer NOT NULL DEFAULT 0
);

ALTER TABLE workflows.human_tasks
    ADD COLUMN IF NOT EXISTS submission_point boolean NOT NULL DEFAULT false;

ALTER TABLE records.form_submissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.form_submissions FORCE ROW LEVEL SECURITY;
ALTER TABLE records.submission_counters ENABLE ROW LEVEL SECURITY;
ALTER TABLE records.submission_counters FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON records.form_submissions;
CREATE POLICY isolation ON records.form_submissions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

-- #77's RESTRICTIVE Partner policy, copied from records.business_records.
DROP POLICY IF EXISTS partner_scope ON records.form_submissions;
CREATE POLICY partner_scope ON records.form_submissions AS RESTRICTIVE
    USING (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid))
    WITH CHECK (current_setting('app.partner_mode', true) = 'internal'
           OR (current_setting('app.partner_mode', true) = 'partner'
               AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid));

DROP POLICY IF EXISTS isolation ON records.submission_counters;
CREATE POLICY isolation ON records.submission_counters
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT ON records.form_submissions TO egx_records;
GRANT SELECT, INSERT, UPDATE ON records.submission_counters TO egx_records;
