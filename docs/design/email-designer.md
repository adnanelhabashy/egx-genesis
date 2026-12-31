# Email designer — build-ready design (T11)

User decision 2026-12-31 (choice C): Admins compose the approval email from blocks in Arabic and English, with preview and test send. This design is what T11 builds. The ADR-0061 change it needs is in the last section.

## What is built

One Admin-only screen where a Platform Admin assembles the approval email from six block types: **logo, heading, text, button, divider, footer**. Each block exists twice (Arabic and English); the sender's language picks which render is used. The editor is Puck (`@puckeditor/core` 0.24.2, already in `web/package.json`), following the same pattern as `web/src/studio/PageEditor.tsx`.

Hard rules, all enforced server-side (the browser only edits JSON):

1. **No custom HTML, CSS or scripts.** Blocks are data, not markup. The only HTML producer is a server renderer that turns the block list into email-safe table-based HTML plus a matching plain-text part. The browser never sends HTML.
2. **No business data or variables.** Blocks carry static text only. The only dynamic values are the recipient's display name (optional, off by default) and the approval link, both inserted by the server at send time (ADR-0037: no business content in email, links not content).
3. **The approval-link button block is required, exactly once, and cannot be retargeted.** Its label is editable in both languages; its URL is not — the server always injects the token URL from T9's send call. The button must always be visible: it is rendered as real text on a solid button with contrast that passes the same WCAG check as `EgxGenesis.Themes/ThemeTokens.cs` (text/background ≥ 4.5:1), never as an image, and it cannot be moved into an image block or deleted. A layout that fails these checks does not render — the error names the block.
4. **Images are embedded, never remote.** The logo/image block accepts PNG or JPEG only (content checked from bytes, same magic-number style as `ThemeTokens`), max 256 KB each and max 1 MB total per email. Images are embedded in the message (base64 content-id); there is no remote URL field.
5. **Size limits.** Max 12 blocks per language, 200 characters per text block, 100 per heading, 250 per footer. Excess is refused with the block named.
6. **Admin-only, every edit audited — atomically.** Save and test-send endpoints live under the Admin area like `src/EgxGenesis.Api/AdminDataModel.cs`; each save and publish writes its audit row in the SAME PostgreSQL transaction as the design change (T17: a published design can never serve unaudited — an audit-store failure rolls the design back). Test send commits its audit row before the send, so an email can never leave unrecorded.
7. **Colours** come from a small palette validated with the same hex/contrast rules as `ThemeTokens.cs`; text colour and background pairs that fail contrast are rejected at save time.

## Data and migration (055)

Schema `email`: created by `bootstrap.sql` at initdb and — for existing databases, where the deploy path runs only the migration runner — by the `worker migrate` command's ensure step, which uses the Platform DDL login (`Platform:DdlConnectionString`, the one deploy-path identity that can create schemas; the runner's egx_deploy/egx_migrator roles deliberately lack CREATE on the database, which is why MigrationGuard still forbids schema DDL in migration files). Schema owner is egx_ddl, with ALL granted to egx_migrator so the runner can create the tables. `email.email_designs`: one Draft and one Published row (unique index on status), version bump per save, blocks JSON validated on every write, `updated_by`, `updated_at`. `email.email_deliveries`: the sealed, rendered approval email — `html_cipher`, `text_cipher`, `url_cipher`, `images_cipher` (AES-256-GCM; key from the secret store by reference — `EmailDesigner:DeliveryKeySecret` names the reference, default `EmailDesigner:DeliveryKey`), state, attempts; **wiped to NULL in the same transaction that marks it Sent**. Migration 055 owns both tables; T6 used 053, T8 has 054. Upgrade proof: `MigrationsTests.Email_designer_upgrade_works_on_a_main_state_database` runs the bootstrap-minus-email + ensure + runner sequence on a throwaway database.

## Server render and send — the one function T9 calls

```csharp
// In EgxGenesis.Modules.Audit (EmailDesigner.cs).
Task SendApprovalEmailAsync(
    Guid approverUserId,            // named, registered, TOTP-enrolled (T9 checked this)
    string approvalUrl,             // the single-use token URL minted by T9; the ONLY link
    string language,                // "ar" or "en": picks the block render
    CancellationToken ct);          // joins the CALLER's Application transaction (ADR-0053)
```

It loads the published design (or the default layout), renders both HTML (tables, RTL `dir` for Arabic) and plain text, seals the rendered mail plus the URL, inserts one `email_deliveries` row, and enqueues kind `email.approval` whose payload carries only `{ userId, deliveryId }` — never the URL. The outbox worker unseals, sends through the `IRelaySender` HTML path (`SmtpRelaySender` now builds multipart/alternative with images as `cid:` LinkedResources; its plain-text path and the nine existing `NotificationTemplates` kinds are untouched), and in the acknowledge transaction marks both rows Sent and wipes the delivery. The single-use token URL therefore exists only in memory and the SMTP exchange; the worker test proves it appears in no outbox payload, notification or audit row. Test send (below) is an immediate, non-durable send for layout checking.

## Screens

- **Designer** (Admin): Puck canvas with the six blocks, a language toggle (ar/en) editing both renders, a palette panel, block-limit indicators, preview, and "Send test to me".
- **Preview**: on-screen approximation in a `sandbox=""` iframe (no scripts, no origin); the server remains the only producer of the email HTML.
- **Test send**: an immediate send to the signed-in Admin's own directory address only (no recipient field exists), rendered from the Admin's current editor document in the selected language with the harmless placeholder URL `https://example.invalid/approval`. The logo block's image uploads in the designer (PNG/JPEG, 256 KB client- and server-checked, embedded, never remote).
- **Delivery without a relay**: the approval email is the only channel for an email-only approver, so when no SMTP relay is configured the worker fails the message terminally with a clear reason and keeps the delivery sealed (Pending) for T9's reissue — it never acknowledges as Sent without delivery (T17).
- No live token ever appears in the designer, preview, audit details, or logs — only at actual send.

## Reused files (from CodeGraph, on main)

- `src/EgxGenesis.Modules.Audit/NotificationTemplates.cs` — kind constants and the render seam the designer sits beside.
- `src/EgxGenesis.Modules.Audit/RelaySender.cs` — `IRelaySender`/`SmtpRelaySender`; extended, not replaced.
- `src/EgxGenesis.Modules.Audit/AuditModule.cs` — `IOutbox`, `IAudit`.
- `src/EgxGenesis.Worker/OutboxWorker.cs` — the claim/acknowledge loop, plus the `email.approval` branch.
- New: `src/EgxGenesis.Modules.Audit/EmailDesigner.cs` (block model, validation, renderer, sealing, store, sender, deliveries), `src/EgxGenesis.Api/AdminEmailDesigner.cs` (Admin endpoints), `web/src/runtime/admin/EmailDesigner.tsx` (the Puck screen).
- `src/EgxGenesis.Themes/ThemeTokens.cs` — hex and contrast validation to mirror.
- `src/EgxGenesis.Api/AdminDataModel.cs` — Admin endpoint/policy pattern.
- `web/src/studio/PageEditor.tsx` — Puck setup to copy (config, drag-drop, save).
- `web/src/i18n/strings.ts` — Admin UI strings, ar/en.
- `web/src/runtime/admin/auditFormat.ts` — add detail-label keys for the new audit events.

## Tests (targeted, with T11's build)

Schema validation refuses: unknown block, HTML in text, contrast failure, two link blocks, zero link blocks, oversized image/block counts, remote image URL. Render: HTML+text parity, RTL dir for Arabic, link injected once, images embedded. Send: test send goes only to the Admin's own address; publish/save/test-send each append one audit row. Existing nine kinds unchanged.

## ADR-0061 change (text to add)

One paragraph in ADR-0061, status stays proposed: the Email Approval notification may use an Admin-designed layout composed from the platform's fixed block set and rendered by the server; the email remains link-only (one Review-and-sign button, no document, no business data, no business variables), and the approval URL is always injected by the platform at send time and cannot be edited, hidden or retargeted in the designer. ADR-0037's links-not-content rule is unchanged.

## Assumptions for the lead

Recipient display name is off by default (simplest design that meets the brief). One published design platform-wide, not per Application. Receipt page content is T9's scope.
