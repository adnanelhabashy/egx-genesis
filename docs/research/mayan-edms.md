# Mayan EDMS as the Genesis document store — research

Team run RD6D1642F (issue T1) · Brief: Mayan EDMS document store and e-signature approval steps · Companion: [esignature-email-approval](esignature-email-approval.md) · To be cited by ADR-0059+

**Verdict: VIABLE with conditions.** Mayan EDMS 4.12.2 (the latest community release, GPL-2.0) runs self-hosted and offline from the official multi-arch image, stores its document files in a dedicated SeaweedFS bucket over S3 (django-storages, path-style verified), exposes a full OpenAPI-documented REST API with token auth, has an OIDC app for Keycloak login, ships `ar` and `ar_EG` locales, and is themeable with a Django overlay app (no fork). Conditions: Arabic Tesseract data and RTL rendering must be verified on the real image (T3/T7), Whoosh Arabic search quality must be measured (T3), Mayan superuser/all-staff visibility must be constrained so Genesis-owned documents stay unreadable inside Mayan, and Mayan is GPL-2.0 — fine as an unmodified network service, never fork it.

## Release, image, licence

| Fact | Evidence |
|---|---|
| Latest community release: **4.12.2**, published 16 Sep 2026; `master` HEAD is 4.12.2+39 (`__build_string__ 'v4.12.2-39-g16850d008cb'`, `__version__ '4.12.2'`, Django 5.2). A "Version 5.0" milestone is open — pin the 4.12 series and monitor. | [PyPI mayan-edms](https://pypi.org/project/mayan-edms/), [mayan/__init__.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/__init__.py), [GitLab milestone 27](https://gitlab.com/mayan-edms/mayan-edms/-/milestones/27) |
| Docker image `mayanedms/mayanedms:v4.12.2`, pushed 2026-09-17. Index digest `sha256:03f7f43a686433e7dfc1151c3df37d8c376149e59b026008a5e846e578f03747`; amd64 `sha256:8833b6d9622d80831d2b054849aaf470fe06a00e74f667128f98ff8b28247b6f`; arm64 `sha256:212f8f36051f611b338b063707d00173ffba5eba507fddcf1c9d9f5894b9bcfb`. Pin by digest per ADR-0010/0046; mirror in Harbor. | [Docker Hub tags API](https://hub.docker.com/v2/repositories/mayanedms/mayanedms/tags/?page_size=25) |
| Licence: **GPL-2.0**. Verified against the actual `LICENSE` file in the source tree at `master` (verbatim GPL-2.0 header pointing at gnu.org/old-licenses/gpl-2.0) and `__license__ = 'GPL 2.0'`. Not assumed — read from the repo that is 4.12.2+commits. | [LICENSE](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/LICENSE), [mayan/__init__.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/__init__.py) |
| Meaning under ADR-0050: GPL-2.0 is free/open source, so the licence filter passes. Mayan is an independent network service (separate container, Genesis calls it over HTTP REST): Genesis code never links to Mayan code, so there is no derivative-work question for the platform. GPL-2.0 (unlike AGPL) has no network-use source-offer duty. The obligation triggers only if we *modify and distribute* Mayan source — avoided by the overlay constraint (settings + theme app + translations on top of the unmodified image). | ADR-0050 |
| Key dependency licences from `requirements/production.txt` (pin set of 4.12.2): Django 5.2.17 BSD-3, DRF 3.17.2 BSD, boto3 1.40.24 Apache-2.0, django-storages 1.14.6 **BSD-3 verified against its LICENSE file**, mozilla-django-oidc 5.0.2 MPL-2.0, celery 5.6.3 BSD-3, pypdf 6.16.1 BSD-3, Whoosh 2.7.4 (pure-Python), pycryptodome 3.23.0 (public-domain/BSD), pyotp 2.9.0 (MIT per PyPI), django-auth-ldap BSD. Optional/outside-service libs also present but not required: elasticsearch 9.4.0 (Apache-2.0), ollama 0.6.2 + openai 2.53.0 (MIT per PyPI), sentry-sdk, google-cloud-storage. Tesseract binary is Apache-2.0 (its legal text is embedded in `mayan/apps/ocr/dependencies.py`). | [requirements/production.txt](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/requirements/production.txt), [ocr/dependencies.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/ocr/dependencies.py), [django-storages LICENSE](https://raw.githubusercontent.com/jschneier/django-storages/1.14.6/LICENSE) |

## Architecture and required services

Mayan 4.12 is a Django 5.2 monolith plus Celery workers. The official `docker/docker-compose.yml` runs: PostgreSQL 14 (`postgres:14.15-alpine3.21`), RabbitMQ 4.0 (`4.0.9-management-alpine`), Redis 7.4 (`7.4.5-alpine3.21`), optional Elasticsearch 7.17 profile, and a `setup_or_upgrade` job that runs migrations before the app starts. ([compose file](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/docker/docker-compose.yml))

- **All of these run offline.** RabbitMQ/Redis/PostgreSQL have no outbound dependency. Elasticsearch is optional and not needed (see search below). ClamAV signature feeds, Let's Encrypt and Sentry are the only network-referencing features and all are avoidable (see inventory).
- The image bundles LibreOffice, poppler-utils, tesseract-ocr, ghostscript for preview and OCR pipelines (lineage from the project's Docker build; the current build repo is not public — **verify the exact package list and the Arabic tessdata on the real v4.12.2 image in T3**).
- Minimum 4 GB RAM, recommended 16 GB ([requirements](https://docs.mayan-edms.com/chapters/requirements.html)) — a capacity consideration for the identical-hosts compose deployment (ADR-0044); the Mayan stack adds three stateful services (PostgreSQL, RabbitMQ, Redis) beyond our existing Postgres and SeaweedFS. **Reuse options for T4:** Mayan can point at a separate database in the existing PostgreSQL container, and Redis could serve as Celery broker instead of RabbitMQ (MAYAN_CELERY_BROKER_URL), but the official default (RabbitMQ) is battle-tested — decide on simplicity vs blast radius.

## S3 storage on SeaweedFS

Document files go through the pluggable storage setting `DOCUMENTS_FILE_STORAGE_BACKEND` (dotted path) with `DOCUMENTS_FILE_STORAGE_BACKEND_ARGUMENTS`; the 4.12.2 default is `django.core.files.storage.FileSystemStorage` under the media root ([documents/settings.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/documents/settings.py), [literals.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/documents/literals.py)).

Switching to SeaweedFS S3 in a **dedicated bucket** (not `egx-attachments`, per the Architect's constraint):

```
DOCUMENTS_FILE_STORAGE_BACKEND = 'storages.backends.s3.S3Storage'
DOCUMENTS_FILE_STORAGE_BACKEND_ARGUMENTS = {
  'bucket_name': 'mayan',
  'endpoint_url': 'http://seaweedfs-s3:8333',
  'addressing_style': 'path',
  'access_key': ..., 'secret_key': ...,
}
```

Verified facts that make this work: Mayan pins `django-storages==1.14.6` and `boto3==1.40.24`; django-storages 1.14.6's S3 backend reads `AWS_S3_ENDPOINT_URL` and `AWS_S3_ADDRESSING_STYLE` (`'path'` supported) and passes them into the boto3 client (`storages/backends/s3.py`, lines 347, 420, 434 in the 1.14.6 source) — path-style against SeaweedFS is exactly what our own `S3AttachmentStore` already speaks (SigV4, path-style, `src/EgxGenesis.Modules.Records/S3AttachmentStore.cs`). django-storages licence verified BSD-3 above.

Consequences and notes:

- Page-image cache, shared/temp storage stay local to the container (`DOCUMENTS_FILE_PAGE_IMAGE_CACHE_STORAGE_BACKEND`, `STORAGE_SHARED_STORAGE` — [storage/settings.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/storage/settings.py)); only the document files (and detached signatures, which live in the DB) need the bucket. **T3 acceptance: an uploaded file appears in the `mayan` bucket** — check with SeaweedFS filer/weed shell.
- Secrets by reference (invariant): S3 credentials reach Mayan via env/config injected from OpenBao at deploy time, never baked into images or committed.
- Mayan hashes every document file (SHA-256 per `DOCUMENTS_HASH_BLOCK_SIZE` in documents settings) — usable for the Genesis-side hash cross-check after upload.

## REST API, search, OCR, signatures, OIDC

| Capability | Finding | Evidence |
|---|---|---|
| REST API | Full OpenAPI 3 schema (drf-spectacular 0.30) at `/api/v4/`, DRF token auth (exempt from session login), configurable throttling added in 4.12. Endpoint families registered per app: documents/files/versions/pages, metadata, tags, cabinets, indexes, signatures, OCR, checkouts, comments, sources, ACLs, users/groups, trash, events, quotas, document workflows. | [rest_api/apps.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/rest_api/apps.py), [4.12 release notes](https://docs.mayan-edms.com/chapters/releases/4.12.html) |
| Full-text search | Backends shipped: `whoosh` (default, pure-Python, offline), `django` (ORM), `elasticsearch` ([backends dir](https://gitlab.com/mayan-edms/mayan-edms/-/tree/master/mayan/apps/dynamic_search/backends)). Choose Whoosh offline. | [dynamic_search](https://gitlab.com/mayan-edms/mayan-edms/-/tree/master/mayan/apps/dynamic_search) |
| OCR | Tesseract backend only ([ocr/backends/tesseract.py](https://gitlab.com/mayan-edms/mayan-edms/-/tree/master/mayan/apps/ocr/backends)); auto-OCR per document type (`OCR_AUTO_OCR`). Arabic (`ara`) traineddata presence in the image is **UNVERIFIED** — check in T3; if absent, supply tessdata as a mounted data volume (no image fork). | [ocr/settings.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/ocr/settings.py), [ocr/dependencies.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/ocr/dependencies.py) |
| Mayan file signatures | **GPG signatures, not django-mfa2** (lead correction applied). `document_signatures`: detached + embedded signatures over document files, with permissions, events and REST API; handled by `django_gpg` (`SIGNATURES_BACKEND`, `SIGNATURES_BACKEND_ARGUMENTS`, `SIGNATURES_KEYSERVER`). Keys are imported into a keyring managed by Mayan; the default keyserver query needs network, so offline operation means manual key import via UI/API and treating the keyserver as unreachable (or pointing it at an internal one). | [document_signatures/apps.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/document_signatures/apps.py), [django_gpg/settings.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/django_gpg/settings.py) |
| Keycloak login | `authentication_oidc` app built on `mozilla-django-oidc==5.0.2` (MPL-2.0), exempting `/oidc/*` from login and adding user-menu OIDC entries. Keycloak realm integration is feasible; **exact env var names for realm/client settings to be confirmed against the running image in T3** (settings module of that app). Related auth apps: `authentication_otp` (TOTP 2FA, pyotp, offline), `authentication_attempts` + django-axes lockout, LDAP backend. | [authentication_oidc/apps.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/authentication_oidc/apps.py), production.txt above |

## Authorization: Genesis stays the only door to Records and their files (lead correction 1)

Mayan must keep its own Keycloak login (later EGX central DMS), so Mayan ACLs are **not** disabled or bypassed; instead Genesis-owned documents must be unreadable to Mayan users who lack Genesis permissions:

1. **No Partner/External user ever gets a Mayan account or network route to Mayan** (brief constraint). Mayan UI sits behind the gateway reachable only by EGX staff document-admin roles.
2. **Service identity ingestion**: Genesis pushes documents through the REST API under a dedicated Mayan service user; documents are created with ACLs granting access only to that service identity's group. Mayan staff users get no grant, so Mayan-native search/listing/preview does not surface Genesis-owned files — verified per-document in T3 negative tests ("a user without Genesis permission gets no file, preview or search result" extends to Mayan-side checks).
3. **Defense in depth**: Mayan superusers can see everything by design, so step 1 (few, trusted Mayan admins) is the real boundary; the `acls` app (role-based, per object type) and the `organizations` app (org-level grouping that maps naturally onto Genesis Applications) mirror Genesis scoping as a second layer.
4. Genesis-side authorization is unchanged and authoritative: file/preview/search requests enter through Genesis Endpoints, which check application/record/field/partner scope (ADR-0047) and then call Mayan with the service token; Mayan results are filtered to Records the caller may see. Mayan's own `events` app is a plain audit trail inside Mayan and never substitutes for the Genesis tamper-evident audit (ADR-0023) — every Mayan call Genesis makes is also recorded on the Genesis side.

## Complete feature inventory (Mayan 4.12.2 app list)

Status: **Works offline** = no outside service needed at runtime. ar/en = Arabic (`ar`, `ar_EG` locales shipped, verified present in source per app) and English UI strings.

| Feature (app) | Status | ar/en | Notes |
|---|---|---|---|
| Documents, files, versions, pages (`documents`) | Works offline | ar + ar_EG verified | Hashes (SHA-256), trash with delayed permanent deletion, Recently accessed lists |
| Trash / retention (`documents`: per-document-type retention policies) | Works offline | yes | **Verified in source**: `DocumentType` carries `trash_time_period/unit` and `delete_time_period/unit` (auto-trash and auto-permanent-delete intervals) plus document-stub pruning; fields are in the DocumentType REST serializer (`mayan/apps/documents/serializers/…`) so retention is configurable via the API (`document_type_retention_policy_views.py`, mixin lines 58–63). Brief's "retention" covered. |
| OCR (`ocr`, Tesseract) | Works offline | yes | Arabic needs `ara` traineddata — verify/mount in T3 |
| Full-text search (`dynamic_search`, Whoosh) | Works offline | yes | UTF-8 indexing; Arabic has no dedicated analyzer/stemmer — measure quality in T3 (acceptance: Arabic scanned PDF found by Arabic search) |
| Previews / conversion (`converter`: LibreOffice, poppler, Pillow, ghostscript) | Works offline | yes | Page images cached locally |
| Document types (`documents`) | Works offline | yes | File name patterns, OCR defaults, trash delay per type |
| Metadata (`metadata`, `file_metadata`, exif, eml, msg, pypdf) | Works offline | yes | Metadata types: text, number, date, lookup, existing lookup |
| Tags (`tags`) | Works offline | yes | |
| Cabinets (`cabinets`) | Works offline | yes | Document tree folders |
| Indexes (`document_indexing`) + mirroring | Works offline | yes | Mirroring mounts a FUSE filesystem (needs SYS_ADMIN device) |
| Checkouts (`checkouts`) | Works offline | yes | File lock while editing |
| Comments, favorites, downloads, exports (`document_*`) | Works offline | yes | |
| Duplicates (`duplicates`) | Works offline | yes | Checksum-based detection |
| Redactions (`redactions`) | Works offline | yes | Blackout redaction baked into new versions |
| Linking + web links (`linking`, `web_links`) | Works offline | yes | Web links only navigate outward; no external fetch |
| GPG signatures (`document_signatures`, `django_gpg`) | Works offline (manual key import) | yes | See table above; default keyserver needs network — override/ignore offline |
| Signature captures (`signature_captures`) | Works offline | yes | Stores drawn signature images for embedding — prior art for the e-signature step; the Genesis e-signature flow itself stays Genesis-side per brief |
| Document workflows (`document_states`) | Works offline | yes | **Constraint: never wired to Genesis Workflows — Elsa alone advances them (ADR-0002). Not used by Genesis integration.** |
| Ingestion sources (`sources`, `source_web_forms`, `source_interactive`, `source_staging_*`, `source_watch_*`, `source_periodic`, `source_compressed`, `source_sane_scanners`) | Works offline | yes | SANE needs scanner hardware; staging/watch folders are local |
| Email sources (`source_emails`) | Needs internal mail only | yes | IMAP against an internal server is offline-fine; external mailboxes are outside services |
| Document mailing (`mailer`) | Needs internal SMTP only | yes | Genesis email approval uses Genesis's own RelaySender + templates (ADR-0037), not Mayan mailer |
| AI metadata (`file_metadata_ollama`, `file_metadata_openai`) | Needs outside service | yes | Disabled/excluded under ADR-0010 |
| Google credentials/storage (`credentials_google`, google-cloud-storage) | Needs outside service | yes | Excluded |
| Sentry (`platforms_sentry`) | Needs outside service | yes | Excluded |
| Elasticsearch backend | Optional; excluded | yes | Whoosh chosen |
| Authentication: OIDC (Keycloak), LDAP, TOTP OTP, lockout | Works offline (internal IdP/LDAP) | yes | |
| Organizations (`organizations`) | Works offline | yes | Org-scoped grouping — candidate mirror of Genesis Applications |
| Quotas (`quotas`) | Works offline | yes | Storage quota per user/group |
| Dashboards, statistics, events, announcements, MOTD, messaging | Works offline | yes | Mayan `events` = internal audit log, not tamper-evident |
| Storage wrappers (`storage`: compressed, encrypted via pycryptodome, sharded) | Works offline | yes | Orthogonal to the S3 backend choice |
| Task/lock managers (`task_manager`, `lock_manager`) | Works offline (Redis) | yes | |
| Sequences (`sequences`) | Works offline | yes | Auto-numbering for documents |

## Arabic/English bilingual coverage (lead correction 4)

- Locales `ar` and `ar_EG` ship in the source (verified in `mayan/apps/documents/locale/`); per-app coverage varies — strings missing or poorly translated are overridden in the overlay with a custom Django app carrying our own `locale/ar/LC_MESSAGES/django.po`, and later contributed upstream via Mayan Weblate.
- RTL/LTR layout: Django's i18n machinery plus the Bootstrap-based appearance app; **visual RTL correctness is UNVERIFIED** — screenshot evidence in Arabic is part of T7 acceptance (Genesis look in RTL and LTR).
- Arabic OCR and search: engine support confirmed (Tesseract `ara`; Whoosh UTF-8); **measured quality UNVERIFIED** — T3 measures an Arabic scanned PDF found by Arabic search or reports the limit.
- Dates and emails: Django localizes dates per active language; Mayan mailer templates are translatable — verify in T3/T7.

## Genesis-look overlay that survives upgrades

Mayan is a Django project, so the overlay is a **custom Django app** plus settings, distributed as a thin derived image `FROM mayanedms/mayanedms@sha256:03f7…` (pin the same digest): template overrides for the base/login templates under the app's `templates/` (the appearance app nests them under `appearance/app/…`), a static CSS/logo bundle, and translation catalogs. No Mayan source is forked. Upgrade path: bump the base digest, keep the overlay app; template block drift across Mayan minor releases is the main risk — pin the 4.12 series and re-screenshot on upgrade. The project ships `cookiecutter-mayan` for exactly this scaffolding pattern. Exact extra-apps registration setting to confirm in T3 (Mayan documents app additions under `COMMON_…`/extra-app settings).

## Integration seam with the existing Genesis pipeline (code verified via CodeGraph)

Current attachment pipeline: Form.io component (`web/src/forms/attachment.ts`) → BFF endpoints → `AttachmentsModule` (type gate, quarantine) → `S3AttachmentStore` (SeaweedFS bucket `egx-attachments`, quarantine→clean copy) → `AttachmentScanWorker` (ClamAV). Mayan adds a fifth stage in the **Clean-verdict path only**: push bytes to Mayan REST under the service identity, store the Mayan document id + SHA-256 on the attachment row, verify hash, and only then mark the attachment "stored" (idempotent outbox/reconciler for the at-least-once push). Wrong-type or infected files never reach Mayan because only the Clean copy is ever pushed. Negative authorization tests stay Genesis-side; Mayan-side unreadability is covered by section "Authorization" above. Attachments today emit no audit rows — the Mayan push and later signature/email-approval events must go through `AuditModule.RecordAsync` (ADR-0023/0053 shared-transaction path), not a new log.

## Risks and unverified facts (handed to T3/T4)

1. Arabic tessdata and exact package list in image `v4.12.2` — verify by running it.
2. RTL rendering, Arabic OCR accuracy, Whoosh Arabic search recall — measure (acceptance criteria demand evidence or a measured limit).
3. Exact env var names for OIDC realm settings and the extra-apps registration — confirm against the running image and Mayan's settings reference.
4. GPG key import UX and signature verify flow offline (keyserver default) — confirm in T3.
5. Mayan 5.0 milestone open — track; pin 4.12 series by digest.
6. GPL-2.0 discipline: overlay only, never modify-and-distribute Mayan source.
7. RAM footprint (4–16 GB) plus three new stateful services on the dev/compose host — capacity check in T3.
8. Mayan startup runs DB migrations (`run_initial_setup_or_perform_upgrade`) — compose ordering needed; do not let app start before migrations complete.
9. Default outbound references to block for offline: GPG keyserver, ClamAV freshclam inside the stack (we scan in Genesis already), Sentry, Google, OpenAI/Ollama (unless Ollama is hosted internally — out of scope).

## Addendum — answers to the Architect's ACL/signature questions (message #9)

Confidence: **High** = verified in source/docs this run; **Med** = corroborated by secondary source or strong design convention, verify in T3; **T3** = must be proven against the live 4.12.2 image/schema.

1. **Per-document and global ACLs via REST API?** The `acls` app registers a REST API (it is listed among API families in [rest_api/apps.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/rest_api/apps.py); per-model ACL grants and role management are exposed; Mayan 4.0 added ACLs on individual document **versions** ([Version 4.0 notes](https://www.mayan-edms.com/news/2021/05/version-4.0/)). Exact route names come from the live OpenAPI schema (`/api/v4/` schema rendered by drf-spectacular) in T3 — **Med**.
2. **Do download, version download, preview/thumbnail, OCR text and full-text search all enforce the same document ACL?** Mayan grants access through role-based **object permissions** with an owner check on the model layer — a Django object-permission deep-dive of Mayan 4.12.2's code confirms the enforcement is centralized in the model/permission backend, not per-view ad hoc ([builtwithdjango — object-level permissions](https://builtwithdjango.com/blog/django-document-management-systems), "object permissions plus an owner check"). The REST API chapter documents token-based access to the same resources with the same permission classes ([REST API chapter](https://docs.mayan-edms.com/chapters/rest_api.html)). Search results are filtered to objects the user may view (documented behavior of `dynamic_search`; whoosh backend intersects hits with the permission-filtered queryset) — **Med/High**, with a T3 negative test: a Mayan staff user without ACL on a Genesis-owned document must get nothing from UI search, API search, preview, download and OCR endpoints.
3. **Can a service identity trigger OCR/search/versions without granting them to other users?** Yes by design: OCR runs as a Celery task per document type config (`OCR_AUTO_OCR`) at ingest time, independent of who may later *view* the result; version creation is what upload itself does; both need no grants beyond the service identity's own create/upload permissions. Other users see nothing without an ACL grant — **High** for the mechanism, T3 for the proof.
4. **GPG document-signature scoping?** Signatures are per document file (detached) or per version (embedded); verification state is stored per signature record in Mayan and surfaced per document (events `detached_signature_created` etc. in [document_signatures/apps.py](https://gitlab.com/mayan-edms/mayan-edms/-/blob/master/mayan/apps/document_signatures/apps.py)). Keys are held by Mayan's GPG backend keyring managed through the `django_gpg` app with settings `SIGNATURES_BACKEND`/`SIGNATURES_BACKEND_ARGUMENTS`/`SIGNATURES_KEYSERVER`; signing requires the private key, verification only the public key — so offline verification works if keys are imported manually; the default keyserver lookup must be treated as unreachable offline — **High** for scoping, **T3** for exact backend class and keyring storage location.
5. **T4 design consequences confirmed**: mapping each Genesis Application to a Mayan document type + metadata carrying `application_id`/`record_id`/`field` is consistent with Mayan's model (document types drive OCR, trash delay and naming); ACL mirroring is feasible via the API as defense in depth but stays secondary to Genesis-side authorization, exactly as the Architect proposed — per-document ACL grants through the API are the enforcement point, not disabling ACLs.

## Addendum 2 — verification from a shallow clone (master @834ffec = 4.12.2)

1. **Mayan Signature captures (`signature_captures`) — NOT a fit for the T8 saved-signature store.** Verified in source: `SignatureCapture` is **bound to one Document** (FK, `unique_together = (document, internal_name)`), holds stroke `data` (text), an `svg` vector, printed `text`, and the signing `user`. It has a full REST API (list/create under `/api/v4/documents/{id}/signature_captures/`, retrieve-update-destroy, plus an image-render view) and per-capture object permissions (`signature_capture_view/edit/delete/create`). Critically, applying one is a **converter transformation** (`SignatureCapturePasteTransformation`, `paste_signature_capture_percent`) — a *rendering decoration on page images*, not a new document file or version. Against the Architect's T8 criteria: it is per-document not per-user (a saved reusable signature would have to be pre-created per document); retrieval is per-capture with view permission (owner-only achievable); embedding does not produce a file (fails "signed copy is a new file"). **Recommendation: T8 keeps Genesis's own encrypted, owner-scoped signature-image store**; Mayan Signature captures may still be used inside Mayan-native document handling, but the Genesis Signature Step must not depend on it.
2. **Retention is real and API-configurable** — see the corrected inventory row: per-document-type `trash_time_*` and `delete_time_*` policies exposed through the DocumentType serializer; stub pruning included. No gap to report in T4 for the "retention" requirement; Genesis-side metadata can still carry EGX-specific retention classes.
3. **OIDC settings**: the app registers only `AUTHENTICATION_OIDC_USER_PROFILE_URL` as a Mayan smart setting; realm/client configuration uses standard mozilla-django-oidc Django settings (`OIDC_RP_*`, `OIDC_OP_*`). The exact injection mechanism for a Docker deployment (Mayan env mapping vs settings module) is to be confirmed against the running image in T3 — Mayan's own OIDC documentation chapter covers it.
4. **GPG backend**: `SIGNATURES_BACKEND` default is `mayan.apps.django_gpg.backends.python_gnupg.PythonGNUPGBackend` with `gpg_path /usr/bin/gpg`; default keyserver `pool.sks-keyservers.net` (defunct pool — any keyserver lookup will hang/fail offline; set `SIGNATURES_KEYSERVER` to an internal value or rely on manual import). Signature verification states: good / valid / bad / error / no public key — surfaced per signature.
5. **ACL routes and search permission filtering (now High confidence)**: ACL management routes exist for global ACLs and generic per-object ACLs (`/objects/<app>/<model>/<id>/acls/…`, `/acls/global/`); the acls app ships api_views/serializers (REST routes under `/api/v4/acls/…`, exact paths from the live schema in T3). Full-text search declares a per-model `permission` on each SearchModel (`mayan/apps/dynamic_search/search_models.py`) and filters hits to what the user may view.
