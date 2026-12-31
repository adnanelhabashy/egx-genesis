# Mayan EDMS feature list (4.12.2)

Companion to [mayan-edms](mayan-edms.md) (inventory from the 4.12.2 source) and [mayan-seaweedfs-proof](mayan-seaweedfs-proof.md) (pinned-image proof). Status values:

- **Works offline** — no outside service needed at runtime; runs on an internal network.
- **Needs internal service** — needs a service that may exist on premises (internal mail relay/IMAP, Keycloak, LDAP, scanner hardware); available on premises only if that service exists.
- **Needs outside service** — needs a public or external service (public cloud AI, Sentry, external keyserver); not usable under ADR-0010.
- **Not possible offline** — no offline configuration exists.

**Genesis-owned documents have no Mayan ACL grant for ordinary Mayan users** (only the Genesis service identity role is granted). Mayan-only features that work on a document through Mayan's UI or API — cabinets, comments, checkouts, redactions, document workflows and other Mayan UI features — are therefore **not usable on Genesis Attachments by ordinary Mayan users**; they work on Mayan's own documents. The features Genesis surfaces (OCR and full-text search, previews, version history, document types, metadata, tags, retention fields and GPG file signature state) are reached through Genesis's authorized API.

"T6/T7" says which build task switches the feature on and tests it. A feature is marked "left off" when it is not switched on in T6/T7, with the reason. Arabic and English UI checks and screenshots are T7 deliverables; T3 already produced 16 stock-appearance screenshot pairs in English LTR and Arabic RTL.

| Feature (Mayan app) | Status | ar/en | T6/T7 action |
|---|---|---|---|
| Documents, files, versions, pages (`documents`) | Works offline | Locales present; T7 checks and fills | T6: stored via clean-only REST upload; download, version and preview through Genesis. T7: document list/preview/version screens in ar/en. |
| Trash and retention (`documents` per-document-type retention) | Works offline | T7 checks | T6: Genesis-owned document types created with explicit null trash/delete periods, read-back and drift alert; no deletion of Submission/Signature-referenced files; no automatic deletion job. T7: screen check. |
| OCR (`ocr`, Tesseract 5.5) | Works offline with overlay | T7 checks and fills | T6: mount `tessdata_best` Arabic model, 300 DPI PNG converter config, English and Arabic tests; Arabic suffix measured limit documented (font/segmentation; Tahoma needs PSM 11). T7: OCR screen check. |
| Full-text search (`dynamic_search`, Whoosh) | Works offline | T7 checks and fills | T6: English and Arabic search via API; post-ingest search-ready check and index repair for burst misses; T7: search screens in ar/en. |
| Previews and conversion (`converter`: LibreOffice, poppler, Pillow, ghostscript) | Works offline | T7 checks | T6: preview through Genesis authorization; T7: screens. |
| Document types (`documents`) | Works offline | T7 checks | T6: one Genesis-owned document type per Application, null retention, service-identity ACL. T7: screen. |
| Metadata (`metadata`, `file_metadata`, exif, eml, msg, pypdf) | Works offline | T7 checks | T6: create/read metadata via API, never authority for Genesis fields. T7: screen. |
| Tags (`tags`) | Works offline | T7 checks | T6: tags via API. T7: screen. |
| Cabinets (`cabinets`) | Works offline | T7 checks | T7: available in Mayan UI for Mayan's own documents; not usable on Genesis Attachments by ordinary Mayan users (no ACL grant) and not surfaced in Genesis. |
| Indexes and mirroring (`document_indexing`) | Indexes: works offline. Mirroring: needs host capability (FUSE/`SYS_ADMIN`) | T7 checks | Indexes T7 check. Mirroring **left off**: requires a privileged FUSE mount; not needed for Genesis. |
| Checkouts (`checkouts`) | Works offline | T7 checks | T7: available in Mayan UI for Mayan's own documents; not usable on Genesis Attachments by ordinary Mayan users; not used by Genesis. |
| Comments, favourites, downloads, exports (`document_*`) | Works offline | T7 checks | T7: available in Mayan UI for Mayan's own documents; comments/UI downloads are not usable on Genesis Attachments by ordinary Mayan users (Genesis exposes download through its authorization). |
| Duplicates (`duplicates`) | Works offline | T7 checks | T7 check. |
| Redactions (`redactions`) | Works offline | T7 checks | T7: available in Mayan UI for Mayan's own documents; not usable on Genesis Attachments by ordinary Mayan users; not used by the Genesis signing flow. |
| Linking and web links (`linking`, `web_links`) | Works offline (web links do not fetch) | T7 checks | T7 check. |
| GPG file signatures (`document_signatures`, `django_gpg`, GnuPG 2.4.7) | Works offline with manual key import | T7 checks | T6: keys imported offline (keyserver treated as unreachable), detached verification state read through Genesis; T7: sign/verify screen in ar/en. |
| Signature captures (`signature_captures`) | Works offline | T7 checks | T6: enabled; **not used by Genesis** (document-bound decoration, not a new version; T3). T7: screen. |
| Document workflows (`document_states`) | Works offline | T7 checks | Available in Mayan UI for Mayan's own documents (linear per-document state machine, conditions, typed transition fields, time escalations; no parallel branches/joins); not usable on Genesis Attachments by ordinary Mayan users. Never wired to Genesis Workflows — Elsa alone advances them. |
| Ingestion sources (`sources`, `source_web_forms`, `source_interactive`, `source_staging_*`, `source_watch_*`, `source_periodic`, `source_compressed`, `source_sane_scanners`) | Works offline; SANE scanners need hardware | T7 checks | T6: one configured source used for the REST upload action. T7: source screens and local source check; SANE **left off** (no scanner hardware). |
| Email sources (`source_emails`) | Needs internal service: internal IMAP | T7 checks | **Left off**: no internal mailbox/IMAP account is provisioned for document ingestion in this work; can be enabled later against an internal mail server with one. |
| Document mailing (`mailer`) | Needs internal service: internal SMTP mail relay (available on premises) | T7 checks | T6: configure Mayan SMTP to the internal relay (Mailpit in dev/test). T7: test mail send in ar/en and screen. Genesis Email Approval uses Genesis's own relay, not Mayan's mailer. |
| AI metadata (`file_metadata_ollama`, `file_metadata_openai`) | Needs outside service (Ollama out of scope) | T7 checks | **Left off**: external AI services excluded by ADR-0010; a local Ollama is out of scope for this work. |
| Google credentials/storage (`credentials_google`) | Needs outside service | T7 checks | **Left off**: not needed; SeaweedFS is the storage. |
| Sentry (`platforms_sentry`) | Needs outside service | T7 checks | **Left off**: no external service; platform observability is OpenTelemetry (ADR-0046). |
| Elasticsearch search backend | Needs an extra service; not required | — | **Left off**: Whoosh is chosen (offline, pure Python); Elasticsearch not provisioned. |
| Authentication: OIDC (`authentication_oidc`, Keycloak) | Works offline with internal Keycloak | Verified | T6: Keycloak client and Mayan OIDC env; T7: live OIDC login/logout against the pinned image and repository realm verified in ar/en (`mayan-t7-verification`). Genesis-owned documents stay unreadable to Mayan users without a grant. |
| Authentication: LDAP | Needs internal service (available on premises) | — | **Left off**: Keycloak federates EGX's AD (ADR-0014) and is the single identity provider; Mayan authenticates through Keycloak OIDC, not a second LDAP bind. |
| Authentication: TOTP OTP and lockout (`authentication_otp`, `authentication_attempts`/django-axes) | Works offline | T7 checks | T7: available in Mayan UI for Mayan users; Genesis Email Approval TOTP is separate (ADR-0061). |
| Organizations (`organizations`) | Works offline | T7 checks | T7 check; grouping can mirror Genesis Applications later, not required by Genesis integration. |
| Quotas (`quotas`) | Works offline | T7 checks | T7 check. |
| Dashboards, statistics, events, announcements, MOTD, messaging | Works offline | T7 checks | T7: screens in ar/en. Mayan `events` is an internal log, never replaces Genesis audit (ADR-0023). |
| Fundraisers promotional card (`fundraisers`) | Needs outside service (external promo links/images) | — | **Left off** by the T7 overlay: the login-page Knowledge Base card pulls remote images from the internet; the overlay template renders it empty so the desktop stays offline. |
| Storage wrappers (`storage`: compressed, encrypted, sharded) | Works offline | T7 checks | T7 check; default S3 backend used, wrappers not combined with Genesis signing. |
| Task and lock managers (`task_manager`, `lock_manager`, Redis) | Works offline with Redis | — | T6: Redis broker/results (T3 proved; no RabbitMQ). |
| Sequences (`sequences`) | Works offline | T7 checks | T7 check. |
| Mayan theme/translation overlay (custom Django app) | Works offline | Required for full Arabic | T7: Genesis logo, colours, fonts and login page in RTL and LTR; fill missing Arabic strings from overlay catalogs (T3 examples: Documents 44 of 471, Appearance 15 of 42 missing), no source fork. |

## Switched on and tested in T6

Evidence: [mayan-t6-verification](mayan-t6-verification.md) and the T6 tests (`MayanAttachmentTests 7/7`, `AttachmentTests 13/13`).

- **Works offline, switched on in T6:** Mayan stack on SeaweedFS bucket `mayan` with the two bucket identities (cross-bucket access denied); clean-only push after the Clean verdict with SHA-256 re-read verification, one durable operation claim, correlation-label reconciliation after a lost reply, backfill of pre-existing Clean rows (no deletion), failure handling (retry, Incident, 503 `document_store_unavailable` when Mayan is down); document types with explicit-null retention and drift Incident; previews, version history, OCR text, metadata, tags, retention fields and GPG signature state read through authorized Genesis endpoints (including the task field-hidden pin and per-hit search re-authorization); OCR overlay (`tessdata_best`, 300 DPI PNG, `ara+eng`: Arabic and English scans OCR and search); search-readiness check (OCR text found by search; miss opens `search_index_miss` Incident — the repair is Mayan's `search_reindex` CLI, not a REST call); Redis broker/results and lock manager; SMTP env to the internal relay (Mailpit reachable in dev; send test is T7); Signature captures enabled (unused by Genesis); document workflows available (unwired to Genesis); Keycloak `mayan` OIDC client + backend env (authorize redirect verified; live browser login and screens are T7); service identity via Django ORM provisioning and a DRF API token in the shared secret volume (Mayan OIDC replaces password login).
- **ACL boundary (real pinned Mayan, 34/34 checks):** ordinary user and DMS administrator (non-superuser, no global document-scoped permission) get 404/zero hits for a Genesis-owned document across document, download, preview, OCR, comments, workflows, indexes, export, cabinets, lists and search, while reading a Mayan-native document granted through a per-object ACL. Global role permissions are global: any routine role holding e.g. `comments.comment_view` reaches that document's comments list; routine roles must hold no global document-scoped permission. A Mayan superuser remains the documented audited exception.
- **Not yet exercised (T7):** live Keycloak OIDC login and screens, Mayan mailer send in ar/en, GPG key import/verification UI (T3 proved offline verification), full feature screenshots in both languages.

## Switched on and tested in T7

Evidence: [mayan-t7-verification](mayan-t7-verification.md), `docker/mayan/overlay/` (no fork), screenshots and logs in `C:/Projects/egx-t7-check/shots` (16 English LTR + 16 Arabic RTL captures).

- **Genesis look overlay:** local CSS + bundled SVG mark/wordmark/pattern (no CDN or remote font), Genesis palette in light/dark mapped onto Bootstrap 5, two-pane Genesis login, Genesis mark in the topbar; contrast check passes all 21 WCAG 2.2 AA pairs (`node docker/mayan/overlay/check_contrast.mjs`). The `fundraisers` promotional card is suppressed by the overlay (it loaded remote images); Mayan's install banner no longer prints the bootstrap admin password.
- **Arabic coverage:** 648 missing gettext strings found across 60 apps (Python, templates, JS) before; 0 missing per app after the overlay catalog, with 10 product/technical names intentionally kept in Latin script. Rendered Arabic pages have localized titles/dates (Cairo timezone); remaining English is listed in the verification doc with reasons (Mayan product/copyright, acronyms, third-party JS strings `Page 1 of 1`/`Shift`, seeded mixed-language demo data). Full before/after per-app table is in the verification doc.
- **Live Keycloak OIDC login:** Mayan login → Keycloak realm `egx-genesis` (Genesis login theme, browser LTR/RTL) → callback → Mayan home, proved in headless Chromium against the pinned image; 0 external network requests and 0 page errors across all screens.
- **Feature screens checked in Arabic and English:** login, Keycloak login, home, documents, upload wizard, preview, versions, document types/retention, metadata, tags, GPG signatures, signature captures, OCR, document workflows, setup items, search results. Arabic search `البوصلة` returns the Arabic scan after the documented `search_reindex` repair; English `sextant` returns the English PDF.
- **Mayan mailer:** SMTP relay configured to the internal relay (Mailpit in dev); a Mayan/Django mail send with an Arabic subject delivered to Mailpit. The Mailer UI profile send was not exercised (same SMTP configuration).
- **Not changed:** Genesis code (T7 is compose overlay + setup/docs only).

## Left off (and why)

- Mirroring (FUSE/`SYS_ADMIN`), SANE scanner hardware (no hardware), Email ingestion (no internal mailbox provisioned), LDAP (Keycloak is the single IdP), Elasticsearch (Whoosh chosen), OpenAI/Ollama AI metadata (outside service/out of scope), Google Cloud storage and Sentry (outside services), any public keyserver (offline: manual key import).

## Known limits from T3

- Arabic OCR is font- and segmentation-sensitive: the default `tessdata_fast` model missed the Arial scan; with `tessdata_best` + 300 DPI PNG, Arial, degraded Times and English were found by search in ~6 s; Tahoma's target needed PSM 11, which lowered recall on the other fixtures. A single settings-only configuration did not recover every fixed term.
- English and both text PDFs were searchable by content; an image-only English scan was found in ~5-8 s.
- A burst of four uploads produced documents with OCR text absent from the search index within 50 s; serial runs returned hits. Post-ingestion verification detects the miss and opens an Incident (ADR-0059); the index rebuild itself is Mayan's `mayan-edms.py search_reindex` CLI.
- Missing Arabic catalog strings are significant in several apps (for example Documents 44 of 471, Appearance 15 of 42 missing); T7 fills them in the overlay and checks the screens.
- Mayan memory: ~3.567 GiB idle, 3.989-4.301 GiB during OCR burst (Docker-reported, local measurement); recorded in deployment notes.
