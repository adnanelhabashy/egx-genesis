-- Convert an existing Installation's active v1 Release Form into a Form Definition Version 1
-- keyed "main" (ADR-0006, issue #210). Applied as egx_migrator by the versioned runner (#221);
-- the per-Application set_config admits each row through definition_versions' RLS policy.

CREATE OR REPLACE FUNCTION applications.backfill_definition_versions()
RETURNS integer
LANGUAGE plpgsql
AS $$
DECLARE
    target uuid;
    inserted integer := 0;
    added integer;
BEGIN
    FOR target IN SELECT id FROM applications.applications LOOP
        PERFORM set_config('app.application_id', target::text, true);
        INSERT INTO applications.definition_versions
            (application_id, kind, key, version, draft_revision, content, published_by, published_at)
        SELECT r.application_id, 'Form', 'main', 1, 0, (r.manifest->>'content')::jsonb,
               r.published_by, r.published_at
        FROM applications.releases r
        JOIN applications.applications a
          ON a.id = r.application_id AND a.active_release = r.release_no
        WHERE r.application_id = target
          AND r.manifest->>'schemaVersion' IS NULL
          AND r.manifest->>'content' IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM applications.definition_versions v
                          WHERE v.application_id = r.application_id
                            AND v.kind = 'Form' AND v.key = 'main');
        GET DIAGNOSTICS added = ROW_COUNT;
        inserted := inserted + added;
    END LOOP;
    PERFORM set_config('app.application_id', '', true);
    RETURN inserted;
END
$$;

REVOKE ALL ON FUNCTION applications.backfill_definition_versions() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION applications.backfill_definition_versions() TO egx_applications;

SELECT applications.backfill_definition_versions();
