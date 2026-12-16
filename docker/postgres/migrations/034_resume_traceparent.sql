-- #186: the W3C traceparent of the request or worker span that enqueued a resume request,
-- so the worker's workflow.resume span continues the same trace (no policy changes needed).
ALTER TABLE workflows.resume_outbox ADD COLUMN IF NOT EXISTS traceparent text;
