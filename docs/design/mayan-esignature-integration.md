# Mayan EDMS and e-signature integration design

Design for ADR-0059 (Mayan document store), ADR-0060 (Signature Step and Signed Copy) and ADR-0061 (Email Approval). Evidence: [mayan-edms](../research/mayan-edms.md), [mayan-seaweedfs-proof](../research/mayan-seaweedfs-proof.md), [esignature-email-approval](../research/esignature-email-approval.md), [mayan-feature-list](../research/mayan-feature-list.md). This document records the design only; no schema, API or code is written here.

## 1. Integration map (CodeGraph-verified)

| Concern | Existing code | Change |
|---|---|---|
| Upload, type gate, quarantine, authorization | `src/EgxGenesis.Modules.Records/Attachments.cs` (`AttachmentsModule`, `IAttachments`, `AttachmentBinding`, `AttachmentKeys`), `AttachmentContent.cs`, `src/EgxGenesis.Api/AttachmentEndpoints.cs`, `web/src/forms/attachment.ts` | Unchanged through the Clean verdict. Status endpoint also reports Mayan readiness; download/preview/search/version routes read from Mayan after authorization. |
| Object store | `src/EgxGenesis.Modules.Records/S3AttachmentStore.cs` (`S3AttachmentStore`), bucket `egx-attachments` configured in `src/EgxGenesis.Api/Program.cs` and `src/EgxGenesis.Worker/WorkerHost.cs` | Keep for quarantine and clean bytes; Mayan uses SeaweedFS bucket `mayan` separately. Clean `egx-attachments` objects are never deleted by ingestion or backfill. |
| Scan and verdict | `src/EgxGenesis.Worker/AttachmentScanWorker.cs` (`RunOnceAsync`, `ScanOneAsync`) | On Clean, enqueue the Mayan push instead of leaving the row final. Wrong-type, Infected and Failed rows never enqueue. |
| Attachment rows | `docker/postgres/migrations/029_attachments.sql` (`records.attachments`, RLS) | New migration (T6): Mayan document/version ids, push state, unique link, push outbox/backfill state; RLS and Partner policy copied from the existing table. |
| Task step configuration | `src/EgxGenesis.Modules.Workflows/HumanTaskActivity.cs` (`AllowedOutcomes`, `CommentRequiredOutcomes`, `FieldAccess`, `DistinctFrom`, `OpenTask`), `workflows.human_tasks` | New snapshot inputs for Signature Step and Email Approval; read by `OpenTask`; exposed to the step API and `TaskScreen`. |
| Task completion and resume | `src/EgxGenesis.Modules.Workflows/WorkflowsModule.cs` (`CompleteTask`), `HumanTaskResumeWorker.cs`, ADR-0013 outbox | Signature/approval completion uses the same one-transaction completion + resume outbox. |
| Step UI | `web/src/runtime/TaskScreen.tsx`, `taskForm.ts` | Signature capture, saved-signature selection, required-signature state on Approve; separate confirm/sign/receipt page for Email Approval. |
| Notifications and email | `src/EgxGenesis.Modules.Audit/NotificationTemplates.cs`, `Notifications.cs`, `RelaySender.cs`, `src/EgxGenesis.Worker/OutboxWorker.cs`, ADR-0037 | New Arabic/English notification kind for Email Approval; absolute approver link; optional minimal HTML single-button part with plain-text alternative; Mailpit dev/test sink. |
| Audit | `src/EgxGenesis.Modules.Audit/AuditModule.cs` (`RecordAsync`, `audit.append`), ADR-0023, ADR-0053 | Signature Record, token/TOTP/signing/approval events through `audit.append` in the shared transaction; no parallel log. |
| Authorization | `AttachmentsModule.LoadVisibleAsync`, `ApplicationScope`, `PartnerScope`, `Access.CanAsync` (ADR-0047), step narrowing (ADR-0058) | Same checks before any Mayan fetch; Mayan search filtered through the same authorization. |
| Identity | `docker/keycloak/egx-genesis-realm.json`, ADR-0014 | New Mayan OIDC client; Mayan login only for EGX document-admin roles; approver TOTP enrollment separate from normal sign-in. |
| Deployment | `deploy/compose.yml` (`seaweedfs`), `deploy/.env.example`, `deploy/gateway/`, `docs/deployment.md` | Mayan stack on each host (Mayan 4.12.2, its PostgreSQL 14.15, Redis 7.4.5, bucket `mayan`), gateway allowlist for the confirm page, secrets by reference, capacity note (~4 GB). |

## 2. Target flows

### 2.1 Upload to Mayan (clean-only)

1. Existing upload: type gate → quarantine in `egx-attachments` → `AttachmentScanWorker` ClamAV → Clean copy (`clean/{applicationId}/{attachmentId}`).
2. Worker records Clean and enqueues `attachments.mayan_push` in the same transaction (outbox pattern).
3. Push worker (same worker process): claims the outbox row, resolves the Application's Genesis-owned Mayan document type (create once with explicit null retention and service-identity-only ACL), uploads via `POST /api/v4/sources/{source_id}/actions/document_upload/execute/` (`file` + `arguments` JSON `{document_type_id, language, immediate_mode: true}`), with deterministic metadata (`application_id`, `record_id`, `field`, `attachment_id`) and an idempotency lookup so a retry finds the existing document.
4. Polls for the document file, reads its SHA-256 from Mayan/S3, compares with `records.attachments.sha256`. Match: store Mayan ids, mark stored, audit. Mismatch or failure: no link, retry with backoff, Incident after threshold; clean bytes remain.
5. Status endpoint: `scanState` plus stored readiness. Download/preview/search/version endpoints serve only stored Attachments; before storage a Clean Attachment is "processing" (same not-openable contract as Quarantined).

### 2.2 Read, preview, search and versions

- Every request enters Genesis with the existing authentication (cookie/BFF task/runtime session or step endpoint), passes `AttachmentsModule`/Record/field/Partner/step authorization, then Genesis calls Mayan as the service identity.
- Search: Genesis requests Mayan's full-text search per authorized scope (Application document type + Attachment ids the caller may read) and filters results through the same `LoadVisibleAsync` rule; unauthorized records/fields yield zero results and 404 on direct fetch, never a partial result or a different error.
- OCR uses the required overlay: `tessdata_best` Arabic model at the Arabic tessdata path, 300 DPI PNG rendering (`MAYAN_CONVERTER_GRAPHICS_BACKEND_ARGUMENTS`). Limit recorded: Arabic OCR is font/segmentation sensitive (Tahoma target needed PSM 11, which lowered recall on other fixtures). Search-index readiness is checked after ingestion: if OCR text exists but the document is not searchable within a bounded window, enqueue an index repair/rebuild and raise an Incident; burst ingestion may be paced.
- Version history, metadata, tags, retention fields and Mayan file signature (GPG) state come from Mayan through Genesis; GPG keys are imported offline, the keyserver is treated as unreachable.

### 2.3 Signature Step (in-app)

1. Creator sets the Signature Step inputs on the Human Task activity; Publish validates the Attachment field and methods; `OpenTask` snapshots them on `workflows.human_tasks`.
2. `TaskScreen` shows the signing step. Approve requires a signature: draw on a touch canvas or pick the caller's Saved Signature Image; the browser posts capture data only.
3. Only PDF Attachments are signed. If the stored content type is not PDF, the server refuses with a clear localized message (and audits the refusal), the task stays open, and the approver sees no signature UI; the document is never converted or signed silently.
4. Placement of the signature mark on the page is an open user decision (not decided here; T8 waits for it).
5. Server authorizes the caller on the task and the document, builds the Signed Copy (SkiaSharp + HarfBuzzSharp annotation, PdfPig stamp on a copy of the original PDF), stores it as a new Mayan version/file, reads back the SHA-256, then completes the task with the Signature Record through `audit.append` and the resume outbox in one transaction. Idempotent on task id + action. Reject requires an Outcome Comment and signs nothing.
4. Saved Signature Images: owner-only store, encrypted at rest with a key by reference, type/size checked, never returned to others or written to logs/audit/exports.

### 2.4 Email Approval

1. The step setting and the named approver's enrolled TOTP gate eligibility; role-queue tasks cannot use it. The outbox sends a link-only email (one CTA link, ar/en).
2. `GET /sign/{token}` renders the confirm page only, no state change, no document. The page asks for TOTP; the server checks the token hash, binding, expiry, approver, TOTP window/replay and rate limits/lockout.
3. On TOTP success a short-lived server-side verification ticket (HttpOnly, Secure, SameSite cookie) is issued bound to the token; the page fetches the document only through Genesis with that ticket, localized ar/en with RTL/LTR; the approver draws or applies their Saved Signature Image, then Approve or Reject (Reject requires comment).
4. Approve → Signed Copy stored in Mayan (idempotent on task + token), hashes verified → one transaction consumes the token, appends the Signature Record, completes the task, writes the resume outbox. Reject → one transaction consumes the token, appends the audit event with comment, completes the task, writes the outbox. Receipt page shows outcome, time, signer, method, hashes; no document. Failures leave the task open and the token unconsumed; retries return the same receipt.

## 3. Planned data changes (T6-T9; no SQL in T4)

- `records.attachments`: Mayan document id, version/file id, push state (`Pending`, `Stored`, `Failed`), stored timestamp, unique constraint on Mayan document id; indexes for the push/backfill claim; RLS and Partner policy unchanged.
- New outbox/backfill rows (or columns + claim index): one push per Attachment, attempts, next attempt, last error; backfill reuses the same table for Clean rows with no Mayan link.
- `workflows.human_tasks`: signature step snapshot (required, field, methods, comment required on Reject) and Email Approval snapshot (enabled, expiry) alongside the existing `field_access` snapshot.
- New tables: saved signature images (owner id, metadata, encrypted object reference), email-approval tokens (hashed token, bindings, expiry, consumed time, invalidated reason), approver TOTP credentials (sealed secret, confirmed time, last accepted timestep, lockout state), verification tickets (server-side, short-lived), signature records query view if needed (the audit row is authoritative).
- Audit event types: `attachment.mayan_stored`, `attachment.mayan_failed`, `signature.recorded`, `email_approval.token_issued`, `email_approval.token_refused`, `email_approval.totp_verified`, `email_approval.totp_failed`, `email_approval.locked`, `email_approval.document_viewed`, `email_approval.completed`, `email_approval.receipt_viewed`.

## 4. Configuration and secrets

- Mayan image pinned by digest; Mayan PostgreSQL and Redis pinned by digest; S3 endpoint internal; bucket `mayan`; S3 access/secret keys and Mayan service identity token are Secret References (deploy `.env` from the secret provider; OpenBao where the platform resolves them at runtime).
- Mayan OIDC settings injected via `MAYAN_AUTHENTICATION_BACKEND` / `MAYAN_AUTHENTICATION_BACKEND_ARGUMENTS` (T3 verified injection; live Keycloak login is T6/T7).
- Genesis service identity for Mayan REST: dedicated Mayan user/token with create/upload/read/document-type permissions; no ordinary Mayan user gets grants on Genesis-owned documents.
- OCR: `tessdata_best` Arabic model mounted read-only at the Arabic path; 300 DPI PNG converter arguments; PSM 3 default (PSM 11 only as documented alternate for sparse pages). English + Arabic tested.
- Retention: Genesis-owned document types created with explicit nulls for `trash_time_period/unit` and `delete_time_period/unit`; read-back fails closed; reconciliation alerts on drift.
- Mayan stack memory measured ~4 GB (3.567 GiB idle, 3.989-4.301 GiB during an OCR burst) — recorded in `docs/deployment.md`.

## 5. Authorization matrix and negative tests

Genesis-owned documents carry **no Mayan ACL grant** for ordinary Mayan users: only the Genesis service identity role is granted. Therefore Mayan-only features that act on a document through the Mayan UI or API (cabinets, comments, checkouts, redactions, document workflows/documents states, and similar Mayan UI features) are **not usable on Genesis Attachments by ordinary Mayan users**. Genesis surfaces the document features the brief requires (OCR and full-text search, previews, version history, document types, metadata, tags, retention fields, GPG file signature state) through its own authorized API, and Mayan UI features apply only to Mayan's own documents.


| Actor | Genesis Record/field | Mayan | Expected |
|---|---|---|---|
| Partner/External user | no access | no Mayan account or route | 404/no result on file, preview, search; Mayan unreachable |
| Internal user without Application Role | denied | no grant | 404/no result; no preview/search hit |
| Internal user with read on Record but read denied on Attachment field (or hidden by step) | denied by `AttachmentsModule`/step narrowing | no grant | 404/no result; no preview/search hit |
| Step actor with step narrowing | narrowed rights only | service identity only | sees only fields/step allows |
| EGX document admin (Mayan login) | not a Genesis path | Mayan ACL role | no grant on Genesis-owned documents; sees 404/zero hits unless explicitly granted |
| Mayan service identity | internal worker only | full on Genesis-owned types | never exposed to browsers |
| Mayan superuser | named audited privilege | bypasses Django ACLs | containment by bucket versions, hash reconciliation and audit |

Negative tests (T6-T9): unauthorized file/preview/search return 404/no result; infected/wrong-type never appear in Mayan (integration test with fake/real Mayan); hash mismatch never links; Mayan down returns retryable 503 and never a stale file; email tokens reused/expired/forged/wrong-user refused; GET never approves; wrong TOTP/replay/lockout; ticket cannot access another task; no document before TOTP; saved signature image not readable by another user; signing leaves original hash unchanged.

## 6. Failure modes

| Failure | Behaviour |
|---|---|
| Mayan down at upload | Upload accepted, quarantined/scanned; Clean row held in `egx-attachments`; push retried with backoff; Incident after threshold; status shows processing, no data loss. |
| Mayan down at read/preview/search/version | Authorized request returns retryable `document_store_unavailable` (503); no fallback to stale bytes; existing stored data unchanged. |
| Mayan down at signing/approval | No signed copy, task stays open, token not consumed on a failed attempt; approver sees retryable error; no partial workflow advance. |
| Mayan returns hash mismatch or poll timeout | No link stored; retry + Incident; no duplicate document (idempotent reference). |
| Service identity auth failure | Retry with backoff + alert; never bypass Mayan ACLs. |
| OCR empty or search index miss | Document stored and readable; OCR/search unavailable or missing; detection marks search miss after OCR text exists, queues index repair, raises Incident; measured Arabic limit documented. |
| Scanner/ClamAV outage | Existing behaviour: Attachment stays quarantined/failed, never reaches Mayan (ADR-0028). |
| Worker down | Outbox rows wait; no loss; uploads remain quarantined until worker scans. |
| Keycloak down | Existing login fails closed; Mayan login/direct DMS unavailable; Genesis service-identity calls for already-authorized flows continue if the service token is valid. |
| Mail relay down | Outbox retries (ADR-0037); in-app notifications still deliver; approval link can be reissued (old token invalidated) or the approver uses the in-app step. |
| Token expires or task reassigned/cancelled | Token invalidated; refusal audited; named approver can be reissued a new token. |

## 7. Backfill of existing Attachments

- The same idempotent push job claims existing `scan_state = 'Clean'` rows with no Mayan link, oldest first, rate-limited (configurable batch/concurrency so OCR does not saturate the host).
- Quarantined, `Infected` and `Failed` rows are never migrated.
- During backfill, reads of rows without a Mayan link continue from `clean/...` in `egx-attachments`; once a link exists, reads go through Mayan. No downtime.
- No deletion of `egx-attachments` clean objects in this work; a later, separate operator step (user-approved) may remove them.
- Progress reported (count stored / pending / failed), failures retried and flagged as Incidents; resumable from the claim index after a restart.

## 8. Task breakdown (T6-T9)

- **T6 — Mayan stack and Attachment integration:** compose stack (Mayan 4.12.2 digest, Mayan PostgreSQL, Redis, `mayan` bucket, service identity, OIDC client), migration for Attachment Mayan columns/outbox, clean-only push with hash verification and idempotency, read/preview/search/version/metadata/tags/retention/GPG proxy through Genesis authorization, Mayan-down failure handling, backfill job (no deletion), search-index readiness detect/repair, OCR overlay config, feature-list entries switched on/tested, negative tests (no-permission, infected/wrong-type, hash mismatch), `scripts/test.sh` local run, deployment notes/dependency register.
- **T7 — Mayan Arabic/English and Genesis look:** overlay app (no fork) with Genesis logo/colours/fonts/login page in RTL and LTR; Arabic translation catalogs filling missing strings (for example Documents 44/471, Appearance 15/42 missing), live Keycloak login, screenshots of main screens in Arabic and English, full feature-list check per feature in both languages, Mayan mailer on internal relay, GPG UI check, completion of `docs/research/mayan-feature-list.md`.
- **T8 — Signature Step (draw and image):** snapshot inputs and Publish validation, migration, TaskScreen signing UI, server-side SkiaSharp/HarfBuzzSharp/PdfPig pipeline with Arabic test, new Mayan version with original unchanged, Saved Signature Image owner store with encryption by reference, Signature Record in `audit.append`, idempotency, negative tests, `scripts/test.sh`.
- **T9 — Email Approval:** notification kind and link-only email (ar/en), token/TOTP/ticket tables and endpoints, TOTP enrollment (self-service + audited Admin-assisted), confirm/sign/receipt page ar/en RTL/LTR, rate limits/lockout, reject with comment, one-transaction completion + outbox, idempotency, Mailpit compose service, gateway allowlist, negative tests (reused/expired/forged/wrong-user, GET no-op, TOTP failures), `scripts/test.sh`.
- **T10 — End-to-end verification and test guide:** run the full flow with Mailpit and the pinned stack, record results and limits, write the Arabic/English manual test guide.

## 9. Security review questions for T5

1. Is the Genesis-only door complete: any path where a browser obtains a Mayan token, direct Mayan route, or a preview/thumbnail/search URL that skips Genesis authorization?
2. Mayan ACL proof: can a Mayan user without a grant reach Genesis-owned documents via REST, admin, reports, OCR text, search, exports or document indexes? Superuser containment and auditability?
3. Service identity scope and secret custody: least privilege, rotation, no secrets in logs/images; failure never bypasses ACLs.
4. Approval token: entropy, hashing, constant-time compare, binding, single-use race (concurrent POSTs), expiry, invalidation on reassign/cancel, enumeration/oracle resistance.
5. TOTP: enrollment identity proof (Admin-assisted path), secret sealing, replay window, rate limit/lockout tuning, denial-of-service risk, audit completeness.
6. Verified page ticket: fixation, CSRF, cross-task use, cookie flags, expiry, logout after decision.
7. Confirm page exposure through the internet gateway: allowlist minimality, WAF, CSP/no-referrer/no-store, no third-party assets, gateway allowlist test.
8. Saved Signature Image: owner-only ACL, encryption key handling, type/size checks, no leak in logs/audit/exports, deletion.
9. Signed Copy pipeline: server-only production, original immutability, hash verification, idempotency under retry, PDF parser safety (untrusted PDFs on upload; signed copy generation), Arabic shaping correctness.
10. Retention/trash: explicit-null retention fields, drift alert, no delete of Submission/Signature-referenced files, bucket versioning/backups, hash reconciliation, backfill no-delete rule.
11. Mayan-down and failure paths: no partial workflow advance, no stale data leak, Incident/audit coverage.
12. Audit completeness and tamper-evidence: every privileged/signing/approval event through `audit.append`, no sensitive values (token, TOTP secret, signature image, business content) in audit/email/logs.

## 10. Open items

- EGX Legal sign-off on the evidentiary weight of the Internal Approval Signature.
- Live Keycloak OIDC login against the pinned image (T6/T7).
- Arabic OCR font/segmentation limit and search-index repair behavior proven in T6/T7.
- Mayan 5.0 upgrade: stay on the 4.12 series and re-screenshot overlay after any bump.
- Open: signature placement on the page (user decision; T8 waits for it).
- Open: TOTP enrollment path for an approver who will not log in (audited Admin-assisted).
