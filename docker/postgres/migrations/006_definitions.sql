-- Per-Definition Drafts and immutable Definition Versions (ADR-0006, issue #209): an
-- Application holds several Forms, data models, workflows and role-permission sets, addressed
-- by kind and a stable key. draft_revision makes concurrent saves optimistic. Versions are
-- insert-only by grant, like Releases, so a published Version is never rewritten.
-- No CHECK constraint on kind: the C# DefinitionKind enum (validated at the module and route
-- boundary) is the list, so adding a kind later needs no migration.
-- Idempotent; applied by the versioned migration runner (issue #221).

CREATE TABLE IF NOT EXISTS applications.definitions (
    application_id uuid NOT NULL,
    kind text NOT NULL,
    key text NOT NULL,
    draft_content jsonb NOT NULL,
    draft_revision integer NOT NULL DEFAULT 1 CHECK (draft_revision >= 1),
    updated_by uuid NOT NULL,
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, kind, key)
);

-- Owned here once; #171-b reads draft_revision and published_by/published_at as-is.
CREATE TABLE IF NOT EXISTS applications.definition_versions (
    application_id uuid NOT NULL,
    kind text NOT NULL,
    key text NOT NULL,
    version integer NOT NULL CHECK (version >= 1),
    draft_revision integer NOT NULL DEFAULT 0 CHECK (draft_revision >= 0),
    content jsonb NOT NULL,
    published_by uuid NOT NULL,
    published_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (application_id, kind, key, version)
);

ALTER TABLE applications.definitions ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.definitions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS isolation ON applications.definitions;
CREATE POLICY isolation ON applications.definitions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON applications.definitions TO egx_applications;

ALTER TABLE applications.definition_versions ENABLE ROW LEVEL SECURITY;
ALTER TABLE applications.definition_versions FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS isolation ON applications.definition_versions;
CREATE POLICY isolation ON applications.definition_versions
    USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
    WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
GRANT SELECT, INSERT ON applications.definition_versions TO egx_applications;
