-- #114: every successful signing preview creates a new immutable review intent row with its
-- own id, so completion can bind the exact preview the approver was shown instead of
-- upserting one row per task+actor. Existing rows get an id before the key moves to it.

ALTER TABLE records.signature_intents
    ADD COLUMN IF NOT EXISTS id uuid NOT NULL DEFAULT gen_random_uuid();

DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM pg_constraint c
        JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey)
        WHERE c.conname = 'signature_intents_pkey'
          AND c.conrelid = 'records.signature_intents'::regclass
          AND a.attname <> 'id'
    ) THEN
        ALTER TABLE records.signature_intents DROP CONSTRAINT signature_intents_pkey;
    END IF;
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'signature_intents_pkey'
          AND conrelid = 'records.signature_intents'::regclass
    ) THEN
        ALTER TABLE records.signature_intents
            ADD CONSTRAINT signature_intents_pkey PRIMARY KEY (id);
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS signature_intents_task_actor
    ON records.signature_intents (application_id, human_task_id, actor_id, created_at DESC);
