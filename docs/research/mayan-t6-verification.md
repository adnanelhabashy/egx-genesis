# T6 Mayan stack and Attachment integration — verification

Evidence for the T6 build (ADR-0059). Local only; harness and raw outputs stayed outside the
repository in disposable Compose projects (`egx-t6-check`, `egx-t6-repo-check`); nothing was
pushed. Pinned images are the same digests as in the ADRs and the T3 proof:
Mayan `mayanedms/mayanedms:v4.12.2@sha256:03f7f43a686433e7dfc1151c3df37d8c376149e59b026008a5e846e578f03747`,
Mayan PostgreSQL `14.15-alpine3.21@sha256:9a437826…`, Redis `7.4.5-alpine3.21@sha256:bb186d08…`,
SeaweedFS `4.57@sha256:ac75168c…`.

## Compose stack on SeaweedFS (repository `compose.yml`)

An isolated project (`egx-t6-repo-check`, loopback ports only) brought up `seaweedfs`,
`seaweedfs-init`, `mayan-postgres`, `mayan-redis`, `mayan`, `mailpit` from the repository
`compose.yml` with the staged `tessdata_best` Arabic model (`ara.traineddata`, SHA-256
`ab9d157d8e38ca00e7e39c7d5363a5239e053f5b0dbdb3167dde9d8124335896`). `mayan-setup` ran
idempotently and wrote the `genesis-service` DRF token to the shared volume (never printed).

Against that stack, as the provisioned service identity (token auth):

- create Genesis-owned document type: 201, all four retention fields `null` on read-back;
- upload a scanned Arabic PDF via `POST /api/v4/sources/1/actions/document_upload/execute/`
  (`language: ara+eng`): 201;
- Mayan download and the original fixture have identical SHA-256;
- the file is present in SeaweedFS bucket `mayan` (S3 listing with the Mayan identity, byte
  hash identical): **1 object, uploaded file found in bucket**;
- Arabic query `البوصلة` returns the document through Mayan full-text search in 1.5 s
  (image-only PDF; T3 measured ~6 s for a different fixture);
- Mailpit SMTP reachable from the Mayan container (internal network);
- `GET /oidc/authenticate/` redirects to the Keycloak realm `egx-genesis` with
  `client_id=mayan` and the registered callback path `/oidc/callback/`. Full browser login and
  screens are T7; the running dev realm must be re-imported after the realm JSON change
  (the test fixture imports a fresh realm per run).

`docker compose -f deploy/compose.yml config` validates with dummy required variables and
contains **no Mailpit** service (production uses the internal EGX relay). The Mayan entrypoint
wrapper refuses to start without `MAYAN_ADMIN_PASSWORD`; there is no default or
auto-generated bootstrap admin password in either compose file.

## Architecture finding: Mayan OIDC replaces password login

Mayan supports one authentication backend (`MAYAN_AUTHENTICATION_BACKEND`) and selects the
Django `AUTHENTICATION_BACKENDS` list from it; the OIDC backend (`DjangoAuthenticationBackendOIDC`)
only accepts the OIDC callback. With Keycloak OIDC as the primary login, password login and
the password token endpoint (`/api/v4/auth/token/obtain/`) do not work, so:

- `mayan-setup` runs against the same database/media volume using the Django ORM (no admin
  password, no HTTP), creates the least-privilege identity, attaches the role permissions
  (exact set: 19), and rotates a DRF API token into the shared secret volume;
- `MayanClient` reads `Mayan:TokenFile` (or `Mayan:Token`) and re-reads it after a 401, with
  the old username/password token path kept only for a non-OIDC dev setup;
- the local superuser created by `MAYAN_AUTOADMIN_PASSWORD` (operator secret) cannot log in
  through password endpoints while OIDC is primary, so no bootstrap password is usable.

## Real pinned Mayan ACL matrix (T5 operator/service gate)

Against the real pinned Mayan image with synthetic local accounts (no Keycloak in this probe):
`genesis-service` (global role permissions as provisioned), an ordinary user and a DMS
administrator (non-superuser; ACL/type/role-management permissions only, **no** global
document-scoped permission). For a Genesis-owned document created by the service identity:

| Check | Ordinary | DMS administrator |
| --- | --- | --- |
| document view / download / preview / OCR | 404 | 404 |
| comments / workflows / indexes | 404 | 404 |
| export (POST) | 404 | 404 |
| cabinet add / cabinet documents / cabinet view | 404 | 404 |
| search by correlation label / by Arabic content term | no hit (200) | no hit (200) |
| document list | absent (200) | absent (200) |

34/34 checks passed. Then a Mayan-native document was created by the superuser and granted
through a per-object ACL to each role (`document_view`, `document_file_view`,
`document_version_view`, `document_file_download`, `ocr_content_view`): both the ordinary user
and the DMS administrator received 200 on the document and its download and saw it in their
document list. Mayan global role permissions are global: any routine role holding e.g.
`comments.comment_view` reached a Genesis-owned document's comments list (200, empty), which
is why routine roles must hold no global document-scoped permission and get per-object ACLs
only. A Mayan superuser can read everything; that remains the documented, audited exception.

## SeaweedFS identities

With the repository `docker/seaweedfs/entrypoint.sh`-equivalent two-identity config in the
isolated stack, an object was written to `egx-attachments` by the Genesis identity:

- Genesis identity reading/listing/writing `mayan`: `AccessDenied` (3 attempts);
- Mayan identity reading/listing/writing `egx-attachments`: `AccessDenied` (3 attempts);
- each identity reading/listing its own bucket: allowed.

## Automated tests

- `EgxGenesis.Architecture.Tests`: **7 passed, 0 failed, 0 skipped**.
- `EgxGenesis.Api.Tests` (full fast-suite set): 1664 discovered cases; one `scripts/test.sh`
  invocation exceeds the 60-minute local tool limit on this host, so the same suite was run in
  8 mutually exhaustive filter groups (coverage checked: every one of the 1664 discovered names
  matches at least one group):
  - group 1: 223 passed, 0 failed, 0 skipped;
  - group 2: 219 passed, 3 failed (`ServiceIdentityTests`), 1 skipped — isolated re-run on the
    branch **17/17 passed** and on main **17/17 passed** (order/parallel-state interference,
    not this change);
  - group 3: 228 passed, 7 failed (`StudioTests` Chromium/Elsa Studio UI tests after ~31 min in
    the parallel group), 0 skipped — a representative failing Studio test passed alone; the
    isolated class run logged 0 failures in 30 min before the tool limit (environment speed);
  - group 4: 221 passed, 1 failed (`KeycloakProvisioningTests.Verify_script_…`: WSL
    `/bin/bash` missing on this host), 0 skipped — the same test fails on main without this
    change (1 failed/1);
  - group 5: 221 passed, 0 failed, 1 skipped;
  - group 6: 222 passed, 0 failed, 0 skipped;
  - root-namespace classes whose display name omits the namespace: 173/173 and 164/164 passed.
- Group 1 initially caught two test-fixture gaps caused by the new tables/FK: the shared-table
  reset and the two-host cluster truncate lists did not include
  `records.attachment_mayan_operations`; both were updated and the affected tests passed
  (148/148 paired run, group 1 223/223).
- Targeted sets: `Attachments` 34/34 (includes `AttachmentTests` 13 and `MayanAttachmentTests`
  7; Mayan tests cover clean-only push and hash verification, infected/wrong-type never reach
  Mayan, hash mismatch never links + Incident, lost upload reply reconciles without a
  duplicate, uniform denial for record-without-field / other Partner / task-hidden field plus
  authorized controls, Mayan down = 503 without stale bytes, retention drift reported and
  audited); `KeycloakRealmTests` + `KeycloakProvisioningTests` (minus the WSL-bash test) 7/7;
  `Bff.HumanTaskStepTests` + `Bff.OutcomeCommentTests` 28/28.
- Web: `npm test --prefix web` exit 0; `web/tests/formio-offline.mjs` and
  `web/tests/report-authoring.mjs` pass after `npm run build --prefix web`;
  `scripts/tests/*.test.mjs` fail on this host because they invoke scripts through WSL bash
  (`/bin/bash` missing) — confirmed on main (`try-it.test.mjs`: 2 pass / 2 fail, same WSL
  error).

## T13 review fixes (migration 053, T6 repair)

Eight findings from the independent T13 review (post #65) are fixed on top of T7
(`7ddbee7`), each with a test in `MayanAttachmentTests.cs` / `MayanClientTests.cs`:

1. **Duplicate upload after a lost reply** — `attachment_mayan_operations` now tracks
   `upload_forwarded` and persists the Mayan document id (`mayan_document_id`) as soon as a
   reply is known. A forwarded upload is never POSTed again; reconciliation uses the persisted
   id or exact label search (all pages, up to 1000 hits). Only a definitely-not-sent outcome
   (`MayanNotSentException`: connection refused/DNS/auth/throttle/4xx) clears `upload_forwarded`
   so a Mayan outage retries (test: Mayan down then up stores exactly one document).
2. **Stale worker overwriting its successor** — every claim increments `claim_seq`; all
   terminal writes (`CompleteStored`, `Retry`, `Fail`, remote-id/forwarded updates) carry
   `state = 'InFlight' AND claim_seq = $claim` and skip audit/Incident when zero rows match
   (test: stale claim cannot overwrite a successor's Stored row or append `mayan_stored`).
3. **Multipart retry reusing disposed content** — `UploadAsync` builds fresh request content
   inside the retry factory for every attempt (test: 401 then 429 then 200 each carries a
   complete multipart body).
4. **Search filters after the first global page** — Mayan search now pages through results
   (`page_size=100`, bounded candidate window of 500) and the returned limit applies after
   Genesis authorization (record/field/Partner/task-pin); hidden hits no longer crowd out
   authorized ones (test: 25 hidden leading hits still return the authorized Attachment).
   Residual limit: Mayan's search REST API has no application filter, so scoping is the bounded
   candidate window plus Genesis DB authorization.
5. **Bytes sent before local hash check** — the clean object is read bounded and SHA-256
   verified locally against the scanned row `sha256` before any remote write; mismatch fails
   permanently (`source_hash_mismatch`) with zero remote calls (test: tampered clean object).
6. **Token/body read errors skipping 503/backoff** — token file I/O becomes
   `MayanNotSentException`; response body read/stream failures become `MayanUnavailableException`
   while caller cancellation propagates (tests: missing token file, failing body stream).
7. **Stored-file integrity reconciliation** — `CheckIntegrityAsync` runs every 5 minutes in
   `MayanPushWorker` independent of search readiness, downloads bounded Mayan bytes and compares
   SHA-256; drift writes `attachment.mayan_integrity_drift` + Incident `attachment:{id}:integrity`,
   and `DownloadAsync` refuses tampered bytes as 503 (test: corrupt download -> audited Incident,
   download 503).
8. **Audit outage suppressing search Incident** — the `Missed` transition, audit row and
   `mayan_search_incident_pending` marker commit in one transaction; Incident delivery is
   retried on later polls until success without duplicating the audit (test: miss state, audit,
   Incident, pending retry).

Checks run after the last edit: `dotnet test --filter
"FullyQualifiedName~MayanAttachmentTests|FullyQualifiedName~MayanClientTests"` — 14 passed
before the final two fencing/incident tests were added; those two were then run and passed
(`Stale_claim` 2 passed incl. Outbox stale-claim; `Search_miss` passed in the 3-test run).
No full Api suite was run.

## T14 review fixes (migration 053, T6 repair)

The T14 review (post #75) left five T6 findings; all are fixed on top of `28356c7`, each with a
test in `MayanAttachmentTests.cs` / `MayanClientTests.cs`. The T7 login-page credential fix is
recorded in `mayan-t7-verification.md`.

1. **Pre-053 ambiguous uploads** — migration 053 marks existing `InFlight`/`Reconciling`
   operations `upload_forwarded = true` and adds `mayan_integrity_incident_pending`. Tests: a
   lost upload reply with `FakeMayanClient.LabelDelayChecks` set after the lost reply retries
   without a second `UploadAsync` and stores once the label appears; a seeded pre-053 style
   `Reconciling` row gets the migration backfill and reconciles to the seeded remote document
   with zero uploads.
2. **Search scoped by Application** — isolated pinned-Mayan probe (`egx-mayan-filter-probe`,
   two document types with one uploaded document each): `GET /api/v4/search/documents.DocumentSearchResult/`
   with `q=probe` returned both documents; `q=probe&document_type__id=2&_match_all=yes`
   returned only the type-2 document; the type-3 filter returned only type 3; the same filter
   without `_match_all=yes` returned both (Mayan defaults to OR across fields). `IMayanClient.SearchAsync`
   now takes `documentTypeId`; Attachment search and search-readiness look it up from
   `records.mayan_document_types` for the Application and send `document_type__id` +
   `_match_all=yes`. Upload reconciliation label lookup stays unscoped by unique attachment
   label. Tests: the real `MayanClient` follows three pages through a scripted handler and emits
   the scoped query; a cross-Application control seeds 500 other-type matches ahead of the
   Application's document and still returns the Application's authorized Attachment.
   The probe's SeaweedFS S3 identity hit `AccessDenied` on document-file `PutObject`, so the
   probe matched the uploaded documents by label rather than OCR content; the document-type
   filter and `_match_all` AND semantics are independent of the matched field.
3. **Body-read timeout** — `MayanOptions.BodyTimeoutSeconds` (default 30; config
   `Mayan:BodyTimeoutSeconds`) bounds every response body read (`ReadJson`, `DownloadFileAsync`,
   `PreviewAsync` image) with a linked CTS. A response that returns headers then stalls becomes
   `MayanUnavailableException` (503) within the bound; caller cancellation still propagates as
   `OperationCanceledException`. Covered by scripted-handler tests in `MayanClientTests`.
4. **Missing Mayan file** — a download 404 for the pinned document file raises
   `MayanFileMissingException`. `DownloadAsync` reports integrity drift (audit
   `attachment.mayan_integrity_drift`, Incident, `Drift` state and checked time) and returns 503.
   `CheckIntegrityAsync` does the same for a 404 and continues to the next row (Drift rows are
   excluded from later scans). Incident delivery failure leaves
   `mayan_integrity_incident_pending = true` and a later tick retries it without a duplicate
   audit. Tests cover the download, a missing-plus-valid two-row batch and Incident sink
   failure/retry (`FakeMayanClient.MissingFile` / `MissingFileIds`).
5. **Race-safe `Missed` transition and deterministic stale test** — the Missed UPDATE requires
   `mayan_search_state = 'Pending' AND mayan_search_checks = $expected` and returns the row
   count; only the winning worker appends the audit row and pending Incident marker (a
   two-worker test with an `OcrGate` barrier appends exactly one audit). Direct fault tests
   cover an injected audit failure (row stays `Pending`, check count unchanged, no Incident) and
   an Incident sink outage (marker stays, later poll retries with no duplicate audit).
   `Stale_claim_cannot_overwrite_a_successor` runs `PushNextAsync` directly and awaits the
   fake's `DownloadEntered` signal plus the worker task instead of a fixed 1.5 s delay.

Final check after the last edit: `dotnet test src/EgxGenesis.Api.Tests/EgxGenesis.Api.Tests.csproj
--filter "FullyQualifiedName~EgxGenesis.Api.Tests.Attachments."` — **56 passed, 0 failed,
0 skipped**. The full Api suite was not run.

## Limits

- The real-stack ACL probe used local Mayan accounts, not live Keycloak logins; Keycloak
  client wiring is verified by the realm import tests and the OIDC redirect, full login is T7.
- Search-index rebuild after a burst miss is a Mayan CLI task (`mayan-edms.py search_reindex`);
  Genesis detects the miss and opens an Incident (`search_index_miss`), it does not fork Mayan.
- GPG key import/verification is proven in T3 offline; T6 reads the signature list through
  `/details` (empty when no signature exists).
