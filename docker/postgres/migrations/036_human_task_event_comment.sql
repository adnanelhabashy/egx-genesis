-- Outcome Comment (#382): a step can require a comment for chosen outcomes (usually Return
-- and Reject). The required set is snapshotted on the task like its allowed outcomes; the
-- comment is stored on the completion event in the append-only history. RLS is unchanged:
-- both tables are already Application-scoped and human_task_events is append-only.
ALTER TABLE workflows.human_tasks
    ADD COLUMN IF NOT EXISTS comment_required_outcomes text[] NOT NULL DEFAULT '{}';
ALTER TABLE workflows.human_task_events
    ADD COLUMN IF NOT EXISTS comment text;
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'human_task_events_comment_length'
          AND conrelid = 'workflows.human_task_events'::regclass
    ) THEN
        ALTER TABLE workflows.human_task_events
            ADD CONSTRAINT human_task_events_comment_length
            CHECK (comment IS NULL OR char_length(comment) <= 2000);
    END IF;
END $$;
