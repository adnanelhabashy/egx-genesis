-- Step Field Access (#400): a Human Task step can narrow the Application Role's field
-- permissions per field ('read', 'write' or 'hidden'). The map is snapshotted on the task
-- at creation so a later Release never widens an open step (ADR-0006). RLS is unchanged:
-- the column sits on the already Application-scoped workflows.human_tasks table.
ALTER TABLE workflows.human_tasks
    ADD COLUMN IF NOT EXISTS field_access jsonb NOT NULL DEFAULT '{}'::jsonb;
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'human_tasks_field_access_values'
          AND conrelid = 'workflows.human_tasks'::regclass
    ) THEN
        ALTER TABLE workflows.human_tasks
            ADD CONSTRAINT human_tasks_field_access_values
            CHECK (
                jsonb_typeof(field_access) = 'object'
                AND NOT jsonb_path_exists(
                    field_access,
                    '$.* ? (@.type() != "string" || (@ != "read" && @ != "write" && @ != "hidden"))'
                )
            );
    END IF;
END $$;
