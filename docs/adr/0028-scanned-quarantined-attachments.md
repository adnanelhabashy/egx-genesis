---
status: accepted
---

# Attachments are type-checked, quarantined and scanned before anyone can open them

Business Records and Human Tasks may carry Attachments (needed for Disclosures: financial statements, board decisions, scanned letters). Because External Applications accept uploads from the internet (ADR-0027) that EGX staff then open inside the network:

- Forms upload through our own Attachment Form.io component; Form.io's File component is premium and not used (ADR-0050).
- Only allowlisted types (PDF, DOCX, XLSX, common images) within a size limit are accepted.
- The real type is checked from the file content (signature), not the name or declared type.
- Every upload lands in quarantine and is scanned; nobody can open it until the scan passes. Failed files are kept isolated and the uploader is told.
- Files live in private object storage under an Application-scoped prefix and are downloaded only through an authorized Endpoint.
- Scanning uses EGX's existing antivirus through ICAP if one exists, otherwise ClamAV with signatures from an internal mirror (no outbound internet, ADR-0010).

## Phase 0 P10 result

The P10 spike passed against ClamAV. It rejects a renamed PE executable, distinguishes DOCX and XLSX from other packages, quarantines uploads, and denies downloads until a clean verdict. It isolates EICAR in a PDF content stream and keeps the Attachment unopenable after a scanner connection failure. The INSTREAM client uses the .NET standard library with a bounded deadline and a complete NUL-terminated verdict. PDF coverage and the open ICAP question are recorded in the [Attachment scanning results](../research/attachment-scanning.md).

## Considered Options

- No attachments in the MVP: unusable for real disclosures.
- Attachments without scanning: the highest-risk input path left open.

## Consequences

Whether EGX already has an antivirus or sandbox gateway reachable by ICAP is unknown and is an open fact (architecture spec §11).
