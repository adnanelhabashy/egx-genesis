-- T13 fixes (ADR-0059): claim fencing, upload ambiguity tracking, stored-file integrity
-- reconciliation and retryable search-index incidents.
ALTER TABLE records.attachment_mayan_operations
    ADD COLUMN IF NOT EXISTS claim_seq bigint NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS upload_forwarded boolean NOT NULL DEFAULT false;

ALTER TABLE records.attachments
    ADD COLUMN IF NOT EXISTS mayan_integrity_checked_at timestamptz,
    ADD COLUMN IF NOT EXISTS mayan_integrity_state text NOT NULL DEFAULT 'Unknown',
    ADD COLUMN IF NOT EXISTS mayan_search_incident_pending boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS mayan_integrity_incident_pending boolean NOT NULL DEFAULT false;

-- T14: an in-flight or reconciling operation from before this migration may already
-- have had its upload accepted; reconcile by label and never POST it a second time.
UPDATE records.attachment_mayan_operations
SET upload_forwarded = true
WHERE state IN ('InFlight', 'Reconciling') AND upload_forwarded = false;

CREATE INDEX IF NOT EXISTS attachments_mayan_integrity_check
    ON records.attachments (mayan_integrity_checked_at NULLS FIRST, id)
    WHERE mayan_state = 'Stored' AND mayan_document_id IS NOT NULL;
