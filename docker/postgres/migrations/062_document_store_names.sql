-- The document store seam (ADR-0059): Genesis talks to a document store, and Mayan EDMS is one
-- adapter behind it. The shared columns lose the product name, and document, file and version
-- ids become opaque text, because another store need not number its documents. Existing ids are
-- kept as they are; records.mayan_document_types stays, it belongs to the Mayan adapter alone.
-- A plain rename (not expand-then-contract, ADR-0044): no environment runs this feature yet.

ALTER TABLE records.attachments RENAME COLUMN mayan_document_id TO document_id;
ALTER TABLE records.attachments RENAME COLUMN mayan_file_id TO document_file_id;
ALTER TABLE records.attachments RENAME COLUMN mayan_state TO document_state;
ALTER TABLE records.attachments RENAME COLUMN mayan_stored_at TO document_stored_at;
ALTER TABLE records.attachments RENAME COLUMN mayan_search_state TO document_search_state;
ALTER TABLE records.attachments RENAME COLUMN mayan_search_checks TO document_search_checks;
ALTER TABLE records.attachments RENAME COLUMN mayan_search_checked_at TO document_search_checked_at;
ALTER TABLE records.attachments RENAME COLUMN mayan_search_incident_pending TO document_search_incident_pending;
ALTER TABLE records.attachments RENAME COLUMN mayan_integrity_checked_at TO document_integrity_checked_at;
ALTER TABLE records.attachments RENAME COLUMN mayan_integrity_state TO document_integrity_state;
ALTER TABLE records.attachments RENAME COLUMN mayan_integrity_incident_pending TO document_integrity_incident_pending;
ALTER TABLE records.attachments
    ALTER COLUMN document_id TYPE text USING document_id::text,
    ALTER COLUMN document_file_id TYPE text USING document_file_id::text;
-- 052 meant to mark the Clean files that predate the document store, but the migrator's row
-- policies hid them, so they read as "processing". NO FORCE lets the owner see its own rows.
ALTER TABLE records.attachments NO FORCE ROW LEVEL SECURITY;
UPDATE records.attachments SET legacy_clean = true
WHERE scan_state = 'Clean' AND document_state = 'None' AND document_id IS NULL AND NOT legacy_clean;
ALTER TABLE records.attachments FORCE ROW LEVEL SECURITY;
ALTER INDEX records.attachments_mayan_document RENAME TO attachments_document;
ALTER INDEX records.attachments_mayan_unlinked RENAME TO attachments_document_unlinked;
ALTER INDEX records.attachments_mayan_integrity_check RENAME TO attachments_document_integrity_check;

ALTER TABLE records.attachment_mayan_operations RENAME TO attachment_document_operations;
ALTER TABLE records.attachment_document_operations RENAME COLUMN mayan_document_id TO document_id;
ALTER TABLE records.attachment_document_operations
    ALTER COLUMN document_id TYPE text USING document_id::text;
ALTER INDEX records.attachment_mayan_operations_claim RENAME TO attachment_document_operations_claim;

ALTER TABLE records.signature_operations
    ALTER COLUMN original_document_id TYPE text USING original_document_id::text,
    ALTER COLUMN original_file_id TYPE text USING original_file_id::text,
    ALTER COLUMN signed_document_id TYPE text USING signed_document_id::text,
    ALTER COLUMN signed_file_id TYPE text USING signed_file_id::text;

ALTER TABLE records.signature_intents RENAME COLUMN mayan_document_id TO document_id;
ALTER TABLE records.signature_intents RENAME COLUMN mayan_file_id TO document_file_id;
ALTER TABLE records.signature_intents RENAME COLUMN mayan_version_id TO document_version_id;
ALTER TABLE records.signature_intents
    ALTER COLUMN document_id TYPE text USING document_id::text,
    ALTER COLUMN document_file_id TYPE text USING document_file_id::text,
    ALTER COLUMN document_version_id TYPE text USING document_version_id::text;

ALTER TABLE email.approval_tokens RENAME COLUMN mayan_document_id TO document_id;
ALTER TABLE email.approval_tokens RENAME COLUMN mayan_file_id TO document_file_id;
ALTER TABLE email.approval_tokens RENAME COLUMN mayan_version_id TO document_version_id;
ALTER TABLE email.approval_tokens
    ALTER COLUMN document_id TYPE text USING document_id::text,
    ALTER COLUMN document_file_id TYPE text USING document_file_id::text,
    ALTER COLUMN document_version_id TYPE text USING document_version_id::text;

-- The worker's cross-Application scope is the document push worker's, whatever the store is.
DROP POLICY mayan_worker ON records.attachments;
CREATE POLICY document_worker ON records.attachments
    USING (current_setting('app.document_worker', true) = 'on')
    WITH CHECK (current_setting('app.document_worker', true) = 'on');
DROP POLICY mayan_worker ON records.attachment_document_operations;
CREATE POLICY document_worker ON records.attachment_document_operations
    USING (current_setting('app.document_worker', true) = 'on')
    WITH CHECK (current_setting('app.document_worker', true) = 'on');
DROP POLICY mayan_worker ON records.mayan_document_types;
CREATE POLICY document_worker ON records.mayan_document_types
    USING (current_setting('app.document_worker', true) = 'on')
    WITH CHECK (current_setting('app.document_worker', true) = 'on');

-- The allowed kinds lose the product name too. The constraint comes back once the rows match it.
ALTER TABLE integrations.incidents DROP CONSTRAINT incidents_kind_check;
ALTER TABLE integrations.incidents NO FORCE ROW LEVEL SECURITY;
UPDATE integrations.incidents SET kind = 'attachment_document' WHERE kind = 'attachment_mayan';
ALTER TABLE integrations.incidents FORCE ROW LEVEL SECURITY;
ALTER TABLE integrations.incidents ADD CONSTRAINT incidents_kind_check
    CHECK (kind IN ('data_operation', 'resume_failed', 'activity_faulted', 'start_failed',
                    'attachment_document'));
