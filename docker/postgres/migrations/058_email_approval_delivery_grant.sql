-- T9: reissue/cancel/reset supersede the pending sealed approval delivery row (set it Failed
-- and wipe its cipher columns) inside the workflows transaction; 055 granted only INSERT/SELECT
-- on email.email_deliveries to egx_workflows.
GRANT UPDATE ON email.email_deliveries TO egx_workflows;
