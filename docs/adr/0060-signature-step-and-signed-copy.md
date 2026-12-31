---
status: accepted
---

# A Signature Step signs a server-produced copy and records hashes in the audit

A Creator can configure a Workflow Human Task step to require an e-signature before its Approve outcome: the approver draws a signature on a touch screen or applies a saved signature image, and the signature is placed on the document. The signed copy is a new file; the original is unchanged. The Signature Record holds signer, time, method and SHA-256 hashes in the tamper-evident audit (ADR-0023). PKI/ITIDA certificate (qualified) signatures are out of scope.

## Decision

- **Per-step configuration.** The Human Task activity gets a Signature Step setting, snapshotted on `workflows.human_tasks` at creation like `FieldAccess` and the allowed outcomes (ADR-0058 pattern, `HumanTaskActivity.cs`): whether the step requires a signature, the Attachment field whose document is signed, the allowed methods (`draw`, `saved-image`) and whether Reject requires an Outcome Comment. Approve requires the signature; Reject never signs and always needs an Outcome Comment when the step is a Signature Step. Publish validation refuses an e-signature step with no signature-capable Attachment field, and a task that requires email approval must have a named Assignment (ADR-0061). The snapshot keeps a running instance's step unchanged when a later Release changes it (ADR-0006).
- **The server produces the Signed Copy.** The browser may capture the drawn strokes and send them as an image; it never produces the signed document. The server takes the original PDF bytes from the clean store/Mayan, the signature image (drawn upload or the approver's decrypted Saved Signature Image) and the signer display name, UTC timestamp, method and reason it holds, renders an annotation bitmap with **SkiaSharp + HarfBuzzSharp** (MIT; correct Arabic shaping and RTL bidi) and stamps it as an image layer onto a copy with **PdfPig** (Apache-2.0). The original bytes and version are never edited.
- **Signed Copy is a new Mayan version.** The new PDF is stored as a new Mayan document version/file of the attachment's document (version history shows it; the original stays downloadable), its SHA-256 is read back and verified. Mayan's Signature captures app is not used: it is document-bound and its paste transformation is a page-image decoration, not a new file or version (T1/T3). If T8 finds the version upload API unsuitable for the document type, it creates a new linked Mayan document instead and records the link; the original stays untouched either way.
- **Signature Record and audit.** Recording a signature appends one event through `audit.append` (`AuditModule.RecordAsync`, shared-transaction path ADR-0053, hash chain ADR-0023) with: signer user id and display name, UTC time, method (`draw` or `saved-image`, and email when ADR-0061 applies), Application, Human Task id, original Attachment id, original SHA-256, Signed Copy SHA-256 and Mayan document/version id, and outcome. The audit row is the Signature Record; no parallel log is added. Attachment integrity is also covered by the ADR-0059 reconciliation check.
- **Idempotent.** Signing and completing are keyed on the Human Task id and the approval action/token, so a retried request returns the already-recorded result and never creates a second Signed Copy. Completion, the Signature Record, token consumption and the resume outbox commit in one PostgreSQL transaction (ADR-0013); if the Mayan write or audit fails, the task stays open and nothing is partially signed or advanced.
- **Saved Signature Image.** An approver's reusable signature image is **owner-only**: stored outside the Attachment namespaces, encrypted at rest with a key held by reference (OpenBao, ADR-0046), content-type and size checked on upload (PNG/JPEG, small cap and dimension limit), never returned to another user, never written to logs, audit payloads, exports or emails, modifiable and deletable by its owner, and usable only by that owner at an authorized Signature Step. Each use is audited. The owner store is added in T8 (no reuse of Mayan Signature captures).
- **Legal position.** A Signature Step produces an **internal approval signature**. The ADR does not state that a drawn or image signature has the legal weight of a handwritten signature: the legal and evidentiary weight under Law 15/2004 and its Executive Regulations is an open sign-off for EGX Legal, and this is not a qualified/accredited certificate signature (out of scope). The controls that support the evidentiary case are the named registered signer, the sole-control factors (TOTP for Email Approval, normal login for an in-app step), the immutable original, the hash-paired Signed Copy and the tamper-evident audit.
- **Licences (ADR-0050).** Chosen: SkiaSharp MIT, HarfBuzzSharp MIT, PdfPig Apache-2.0, react-signature-canvas Apache-2.0 (capture only) or a plain canvas; bundled OFL Arabic font. Excluded: iText (AGPL/commercial), QuestPDF (revenue-gated), PDFsharp 6.5+ (AGPL), PdfSharpCore (commercial-chain/ImageSharp and no Arabic shaping), EPPlus, commercial PDF SDKs, and browser-side pdf-lib (client-side production conflicts with the server-authoritative rule).
- **Arabic output.** The Signed Copy must show Arabic document text correctly and the annotation's Arabic signer/date text shaped correctly; this is an acceptance test with an Arabic PDF in T8 (the original text stays in the original PDF; the annotation is a bitmap, so no re-typesetting of the document).
- **Integration points.** `HumanTaskActivity` inputs and `OpenTask` snapshot; `workflows.human_tasks`; `WorkflowsModule.CompleteTask` and the resume outbox; `TaskScreen.tsx` / `taskForm.ts` and the step API; `web/src/forms/attachment.ts`; `AttachmentEndpoints` (authorized document read); `AuditModule`; Mayan version/upload REST endpoints; OpenBao secret resolution.

## Considered Options

- Browser-generated signed PDF: rejected; the server must hold the authoritative document and produce the signed copy (lead decision).
- Stamping text instead of an image: rejected for the signature mark; Arabic shaping and exact mark fidelity are simpler and safer as a rendered bitmap; the document text itself is untouched.
- Mayan Signature captures for signing or storage: rejected (document-bound decoration, owner-only store needed).
- Replacing the original PDF or adding a version in place: rejected; the original is immutable and the Signed Copy is a new file/version.
- Qualified/PKI signature: explicitly out of scope.

## Consequences

- Creators can require a signature per step; approvers sign by drawing or saved image; the record shows the signed copy as a new version with the original intact.
- New UI surfaces (signature capture, saved signature image management, signing step in the Task screen) and a new migration for the step snapshot and signature image owner store; the test suite gains Arabic PDF signing, immutability, idempotency and authorization negative tests.
- Legal weight is an open sign-off for EGX Legal; until it is signed off, the product describes the feature as an internal approval signature.

## Research

- [esignature-email-approval](../research/esignature-email-approval.md) — legal summary, library licence screen, server pipeline, token/TOTP design, excluded libraries.
- [mayan-edms](../research/mayan-edms.md) — Mayan Signature captures and GPG file signatures.
