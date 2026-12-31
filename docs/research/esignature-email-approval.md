# E-signature and email approval — research

Team run RD6D1642F (issue T2) · Brief: Mayan EDMS document store and e-signature approval steps · Companion: [mayan-edms](mayan-edms.md) · To be cited by ADR-0059+ (Email Approval, Signature Step)

**Verdict: FEASIBLE under Law 15/2004 with the user's binding design decision (#12).** A drawn or image-based signature qualifies as an "electronic signature" under Law 15/2004; its evidentiary authority depends on meeting Article 18's conditions (unique link to signatory, sole control, alteration detection), which the Genesis design (named registered approver, TOTP, single-use token, SHA-256 hash-paired signed copy, tamper-evident audit) directly supports. This is research, not legal advice. All PDF/signature libraries below are licence-screened against ADR-0050; the recommended server-side Arabic-safe path is SkiaSharp + HarfBuzzSharp (render the annotation to a bitmap) + PdfPig (stamp the bitmap onto a copy) — zero AGPL, zero revenue-gated licences.

## 1. Egypt legal position (Law 15/2004 + Executive Regulations 109/2005)

Primary source: full English translation of the law and its executive regulations ([Andersen Egypt — Law No. 15 of 2004 translation, PDF](https://eg.andersen.com/wp-content/uploads/2025/10/Law-No.-15-of-2004.pdf)); corroboration: [ITIDA DSCC e-signature page](https://itida.gov.eg/English/Pages/E-Signature.aspx), [WIPO Lex record](https://www.wipo.int/wipolex/en/legislation/details/13546), [UNODC English text](https://www.unodc.org/cld/fr/document/egy/2004/egypt_itida_law_english.html).

| Provision | What it says | Consequence for the Signature Step |
|---|---|---|
| Art. 1 (definitions) | "Electronic Signature: any marks, letters, numbers, symbols or other signs affixed to an electronic document that possess a unique character allowing for the identification of the signatory and distinguishing him from others." | A **drawn signature or applied signature image qualifies** as an electronic signature by definition. No PKI is required for the definition. |
| Art. 14–15 | E-signatures, e-writing and e-documents have the same evidentiary authority as handwritten signatures and official/private documents, provided creation/completion complies with the law and the Executive Regulations' technical standards. | Evidentiary equivalence is conditional on the Art. 18 conditions and exec-reg standards, not automatic. |
| Art. 18 | A signature/document is valid and admissible in evidence if: (a) uniquely linked to the signatory; (b) signatory has sole control over the signing device; (c) any alteration of the document or signature is detectable. | This is the design checklist. Genesis maps: (a) named registered approver + saved-signature ownership + TOTP proof of possession; (b) owner-only saved signature image, TOTP-gated signing session, one-time token bound to that person; (c) SHA-256 of original and signed copy + tamper-evident audit (ADR-0023). |
| Exec Regs Art. 9–11 | Association with the signer is established via a secure signature-creation system **either** linked to an accredited certificate **or** verified by the Authority's examination service; alteration detectability via public/private-key comparison "or any similar means". | The accredited-certificate route is the (out-of-scope) PKI/ITIDA path. The "similar means" route is where a well-evidenced internal signing record stands; its weight is ultimately for a court, so the audit trail must be strong. |
| Art. 23 | Criminal penalties (imprisonment/fine) for forging, altering, or knowingly using falsified e-signatures/documents. | The signing pipeline must make forgery detectable: hash pairing, tamper-evident audit, immutable originals. |

**Position for EGX:** the Workflow Signature Step is an internal approval mechanism whose output is an evidentially-strong electronic signature, not a qualified/accredited certificate signature (explicitly out of scope in the brief). Nothing in Law 15/2004 requires PKI for an internal approval signature to be usable; the risk is purely evidentiary, and it is managed by the Art. 18 controls above. UNVERIFIED: this research has not been reviewed by EGX counsel — flag for legal sign-off in the ADR.

## 2. Email approval — threat evidence and design

Binding user decision (board #12): **LINK ONLY** — ADR-0037 stands, no business content or document in the email; one "Review and sign" button; the secure page demands the approver's authenticator-app (TOTP) code before showing the document; then shows the document in Arabic or English, allows drawing a signature or applying the saved signature image, then Approve or Reject (Reject requires an Outcome Comment), then shows a receipt; no password login; named registered approver with TOTP enrolled in advance; opening the link never approves; no emailed code.

**Why "never approve on GET" is non-negotiable.** Microsoft Defender Safe Links rewrites URLs in inbound email and, at time of click, routes the user through `*.safelinks.protection.outlook.com`; URLs without valid reputation "are detonated asynchronously in the background" — i.e., the wrapped link receives automated GET requests with no human involved ([MS Learn — Safe Links](https://learn.microsoft.com/en-us/defender-office-365/safe-links-about)). Similar prefetching exists in other scanners and mail clients. Any state change on GET could be triggered by a scanner, not the approver. So: GET renders a confirm page only; the decision is a POST (per RFC 9110 §9.2.1 safe methods), and even POST requires the verified page session.

**Token design** (aligns with the Architect's #14, evidence-backed):
- 256-bit random token; only SHA-256(token) stored; bound to (application_id, human_task_id, named approver user_id, document version + SHA-256); single-use; short expiry (24–72 h, capped by task due/cancel); one active token per task (reissue invalidates the old); invalidated on reassign/cancel/instance cancel; wrong-user, reused, expired, forged and tampered tokens refused and audited (acceptance criteria's negative tests).
- After TOTP verification, issue a short-lived server-side verification ticket bound to the token; document preview/download and sign/approve endpoints never accept the raw email token alone.

**The TOTP question (lead correction 2) — what a same-mailbox-adjacent second factor does and does not do.** TOTP here is not out-of-band relative to the mailbox: the email (knowledge/availability of the mailbox) and the phone app (possession of the enrolled device) usually travel together for the same person. What it **does** protect: it stops a leaked/forwarded/replayed link from being actionable by anyone but the approver — the token proves link possession, the TOTP proves the approver's enrolled device is present, so a colleague, attacker with mailbox access but no device, or a scanner cannot reach the document or sign. It binds the act to the *named registered approver*, supporting Law 15/2004 Art. 18 (sole control). What it **does not** protect: a full device compromise (attacker holding both mailbox and phone) or real-time phishing of the code — mitigated by short page session, approve-time re-confirmation of intent, rate limiting and lockout, and the audit trail. Comparison requested by the lead: (a) **one-time code emailed to the same mailbox** — not a second factor at all (same channel as the link; defeats nothing the token doesn't already cover) — rejected by the user decision; (b) **SMS code** — separate factor but needs outside telecom service (offline constraint, ADR-0010), SS7/interception exposure, and cost — rejected; (c) **Keycloak login** — heavier (password + MFA policy machinery), contradicts the "cannot use the system / no password login" requirement, and exposes a general-purpose login surface to the internet — rejected; (d) **authenticator-app TOTP (RFC 6238)** — offline, free, phishable only with effort, enrolment controlled in advance — chosen. TOTP rate limiting/lockout, last-timestep replay refusal, and enrolment path are T5 review scope (architect #14; methodology #13).

## 3. Producing the signed PDF on the server, with correct Arabic

Hard requirement (lead correction 1): the browser may **capture** the drawn signature (canvas) but must never produce the signed document; the server produces the Signed Copy from data it holds (backend authoritative).

**Licence screen of candidate libraries (checked against ADR-0050, licences verified from project licence files):**

| Library | Licence (verified) | Verdict and reason |
|---|---|---|
| **PdfPig** (UglyToad) | Apache-2.0 ([LICENSE](https://github.com/UglyToad/PdfPig/blob/master/LICENSE)) | **Recommended stamper.** Opens existing PDFs, inserts image XObjects via its document builder. Does not shape text — irrelevant in the bitmap approach. |
| **SkiaSharp** | MIT ([LICENSE.txt](https://github.com/mono/SkiaSharp/blob/main/LICENSE.txt)) | **Recommended renderer.** 2D drawing to bitmap with full font support. |
| **HarfBuzzSharp** | MIT ([NuGet licence metadata](https://www.nuget.org/packages/HarfBuzzSharp)) | **Recommended shaper.** Correct Arabic glyph joining/RTL shaping for any text rendered into the annotation. |
| Amiri / Noto Naskh Arabic fonts | SIL OFL-1.1 | Bundled font file (offline); embedding allowed by OFL. |
| **react-signature-canvas** | Apache-2.0 ([LICENSE](https://github.com/agilgur5/react-signature-canvas/blob/main/LICENSE)) | **Recommended capture.** Touch-aware canvas; emits PNG data URL to the server. Capture only — never signs. |
| QRCoder | MIT ([LICENSE.txt](https://github.com/codebude/QRCoder/blob/master/LICENSE.txt)) | Optional: TOTP enrolment QR in the Genesis profile. |
| Otp.NET / other TOTP libs | (not needed) | **Not needed**: RFC 6238 TOTP is ~40 lines on `System.Security.Cryptography.HMACSHA1` (standard library first, ponytail). |
| Mailpit | MIT ([LICENSE](https://github.com/axllent/mailpit/blob/develop/LICENSE)) | Dev/test SMTP sink in compose.yml (acceptance: email approval against Mailpit). |
| ~~iText / iText7~~ | AGPL or commercial | **Excluded** (copyleft/commercial trap). |
| ~~QuestPDF~~ | "Community License": free only under USD 1M revenue; not OSI-approved | **Excluded** per ADR-0050's paid-trap rule ([QuestPDF community license](https://www.questpdf.com/license/community.html), [pricing](https://www.questpdf.com/pricing.html)). |
| ~~PDFsharp ≥ 6.5.0~~ | Relicensed AGPL-3.0-only (was MIT) | **Excluded** ([analysis](https://recursiveai.org/onepdf/articles/pdfsharp-license/)). |
| ~~PdfSharpCore~~ | MIT, but depends on SixLabors ImageSharp (Split License: commercial use above USD 1M needs a paid licence even as a transitive dependency per its terms) and its FAQ states Arabic/Hebrew/CJK shaping is **not supported** | **Rejected**: licence-chain risk for a revenue-large entity + fails the Arabic requirement anyway ([FAQ](https://github.com/ststeiger/PdfSharpCore/blob/master/docs/PdfSharpCore/faq.md), [Socket licence analysis](https://socket.dev/nuget/package/moondigo.pdfsharpcore)). |
| ~~EPPlus~~ | PolyForm Noncommercial | **Excluded**. |
| ~~Syncfusion / Spire / IronPDF / Aspose~~ | Commercial or community-revenue-gated | **Excluded** ([Ank.DocToolkit summary](https://www.nuget.org/packages/Ank.DocToolkit)). |
| pdf-lib (JS) | MIT | Capable, but client-side — conflicts with "server produces the signed document". Excluded by architecture, not licence. |

**Superseded for T8 by ADR-0060 (amended) and T15:** the product uses PDFsharp 6.2.4 page import and a signature-image stamp only; no annotation text (Arabic signer/date or otherwise) is drawn on the Signed Copy, and PdfPig/SkiaSharp/HarfBuzzSharp are not added. The Signature Record holds signer, time, method and hashes; the original document pages and Arabic text are preserved as-is.

**Recommended pipeline (research input, superseded):** server takes (original PDF bytes from the clean store/Mayan fetch, signature PNG from canvas or decrypted saved image, signer display name + timestamp + method + reason) → renders an annotation bitmap with SkiaSharp+HarfBuzzSharp (Arabic shaped correctly, bidi-safe) → PdfPig inserts it as a new image layer on a copy of the original → the Signed Copy is stored as a **new Mayan file/version** (original unchanged) → SHA-256 of both recorded in the Signature Record + `audit.append` (ADR-0023/0053). Idempotent on (task, token) so a retried POST cannot sign twice; Approve/Reject completes the Human Task via the existing outbox (ADR-0013).

**Saved signature image protection** (user decision #12 + architect #14): owner-only, encrypted at rest with a key held by reference (OpenBao), content-type/size checked on upload (PNG/JPEG, small cap), stored outside the shared attachment namespace, never logged or exported, owner-editable/deletable, usable only by that owner in authorized signing steps.

## 4. Gateway exposure of the confirm page (lead correction 4)

The confirm page is an unauthenticated-by-design route on the internet-facing runtime (ADR-0027) so external approvers can use it. What that exposes and the compensations: a public token-verification and TOTP-check surface (brute-force target) → per-IP and per-token rate limiting, exponential backoff, temporary lockout after repeated TOTP failures (audited), constant-time token comparison, no-cache/no-store + nosniff + restrictive CSP headers, no document or record data before TOTP verification, document bytes fetched only through Genesis authorization (Mayan never sees the browser), Arabic/English + RTL/LTR UI, accessibility to WCAG 2.2 AA. The token URL must be treated as confidential (no analytics, no third-party assets, no Referer leakage of the token).

## 5. Integration notes for T4/T8/T9 (from CodeGraph-verified existing code)

- Signature-step config follows the `HumanTaskActivity` snapshot pattern (inputs snapshotted onto `workflows.human_tasks` at creation), outcomes Approve/Reject resume via the existing outbox (ADR-0013) — architect #14.
- Attachments currently emit **no audit rows**; every email-approval and signing event must go through `AuditModule.RecordAsync` (hash chain, ADR-0023/0053 shared-tx path), not a new log.
- Emails go through `RelaySender.cs` (SmtpClient) with ar/en `NotificationTemplates.cs`; Mailpit slots into compose.yml as the SMTP sink; no Mailpit service exists yet.
- Negative-test surface (acceptance): reused/expired/forged/wrong-user tokens refused; no file/preview/search result without Record+field permission — including Mayan-side ACL checks (see mayan-edms.md addendum).

## 6. Unverified / handed over

1. Legal summary not reviewed by counsel — ADR sign-off item.
2. SkiaSharp/HarfBuzzSharp/PdfPig stamping proof with Arabic text — build-time spike in T8 scope (acceptance: signed PDF shows Arabic correctly).
3. TOTP enrolment UX (self-service in Genesis profile vs audited IT-assisted) — T4 decision with T5 review.
4. Font choice (Amiri vs Noto Naskh) — visual QA in Arabic during T8.
5. react-signature-canvas bundle/RTL behaviour — check at build time; a plain canvas fallback is ~40 lines if it misbehaves in RTL.
