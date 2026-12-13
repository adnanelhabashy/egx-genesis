-- Review notes and submissions (issue #216): a Reviewer returns one Definition with a note
-- and a Creator marks the Draft waiting for review. Both are Application data, isolated by
-- the same RLS policy as every other shared table. A note is cleared when its Draft is saved
-- again; a submission is cleared by Return or Publish.
-- Idempotent; applied by the versioned migration runner (issue #221).

CREATE TABLE IF NOT EXISTS applications.review_notes (
    application_id uuid NOT NULL,
    kind text NOT NULL,
    key text NOT NULL,
    note text NOT NULL,
    returned_by uuid NOT NULL,
    returned_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, kind, key),
    CONSTRAINT review_notes_note_not_blank CHECK (btrim(note) <> '')
);
CREATE TABLE IF NOT EXISTS applications.review_submissions (
    application_id uuid PRIMARY KEY,
    submitted_by uuid NOT NULL,
    submitted_at timestamptz NOT NULL DEFAULT now()
);

ALTER TABLE applications.review_notes ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.review_notes FORCE ROW LEVEL SECURITY;
ALTER TABLE applications.review_submissions ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.review_submissions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON applications.review_notes;
CREATE POLICY isolation ON applications.review_notes
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
DROP POLICY IF EXISTS isolation ON applications.review_submissions;
CREATE POLICY isolation ON applications.review_submissions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON applications.review_notes TO egx_applications;
GRANT SELECT, INSERT, UPDATE, DELETE ON applications.review_submissions TO egx_applications;
