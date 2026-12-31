# Mayan EDMS and SeaweedFS proof

T3 · 2026-12-31 · isolated Docker Compose project `egx-t3-mayan-proof` on Windows with Docker Desktop Linux containers.

**Result:** Mayan 4.12.2 stored all four initial PDF fixtures in its own SeaweedFS bucket and returned the same bytes through its REST download. Its document ACLs restricted downloads, previews, versions, OCR results and search. With `tessdata_best` Arabic data and 300 DPI PNG rendering, two separate Arabic scanned PDFs were found by their content through a normal serial upload and search. The default OCR path missed one of those scans, and Arabic OCR recall is still sensitive to font and page segmentation. A four-document upload burst also produced search-index misses independently of OCR.

## Reproduce

The harness, fixtures and raw evidence are local in `C:/Projects/egx-t3-mayan-proof`. Run from that folder. Preload the digests in `compose.yml` and stage the Arabic models with the hashes below. `compose.yml` contains only disposable proof identities and passwords. It publishes Mayan to Windows loopback port 18880 through a TCP relay because Docker Desktop did not publish ports on the internal network. Mayan, PostgreSQL, Redis and SeaweedFS are attached only to the internal network. The relay also joins a separate ingress bridge.

```powershell
docker compose -f compose.yml up -d --pull never
's3.bucket.create -name mayan-t3' | docker compose -f compose.yml exec -T seaweedfs weed shell -master=localhost:9333
./fixtures.ps1
./arabic-corpus.ps1
$env:T3_MAYAN_PASSWORD = 'proof-only-t3-admin'
./rest-proof.ps1
Get-Content bucket-proof.py -Raw |
  docker compose -f compose.yml exec -T mayan /opt/mayan-edms/bin/python -
./arabic-runtime.ps1 -Model fast

docker compose -f compose.yml -f compose.ocr-best.yml up -d --pull never mayan
./arabic-runtime.ps1 -Model best -OnlyFile scan-ara.pdf
./arabic-runtime.ps1 -Model best -OnlyFile times-low.pdf
./arabic-runtime.ps1 -Model best -OnlyFile scan-eng.pdf

docker compose -f compose.yml -f compose.ocr-best.yml -f compose.ocr-psm11.yml up -d --pull never mayan
./arabic-runtime.ps1 -Model best -OnlyFile tahoma.pdf
```

Wait for `GET /api/v4/project/` to return 200 after a Mayan restart. The two `text-*.html.pdf` fixtures were printed from their HTML files using headless Edge with headers and footers disabled. `fixtures.ps1` and `arabic-corpus.ps1` use Windows fonts solely to rasterize the synthetic images. `rest-proof.ps1` assumes the default web-form source is ID 1, which is true for the clean proof instance. Look up the configured source in a different instance. The initial document IDs, including 6–9 in `rest-evidence.json`, include test requests issued while discovering REST routes. The ACL scripts use those discovered result IDs as inputs.

| Component | Version or digest |
| --- | --- |
| Mayan EDMS | 4.12.2, build `v4.12.2-39-g16850d008cb`, image index `sha256:03f7f43a686433e7dfc1151c3df37d8c376149e59b026008a5e846e578f03747` |
| SeaweedFS | 4.57, `sha256:ac75168c58bd25cb9a01ae7e41647373c53a20894ed5696f3aa2d17f12a29e6f` |
| PostgreSQL | 14.15-alpine3.21, `sha256:9a437826bdf12bda56c491f27d06c024d05acef98715baa1bf93df263afe850b` |
| Redis broker and results | 7.4.5-alpine3.21, `sha256:bb186d083732f669da90be8b0f975a37812b15e913465bb14d845db72a4e3e08` |
| Loopback relay | Node 24-bookworm-slim, `sha256:115c0283a4266dd3efe6c0cd3841738842d8fd66fb8b4fd2eebbaee2ff7d27b8` |
| Client libraries inside Mayan | django-storages 1.14.6, boto3 1.40.24 |
| OCR engine | Tesseract 5.5.0, image bundles `eng` and `osd` |
| Arabic model baseline | [tessdata_fast 4.1.0](https://github.com/tesseract-ocr/tessdata_fast/blob/4.1.0/ara.traineddata), SHA-256 `e3206d3dc87fd50c24a0fb9f01838615911d25168f4e64415244b67d2bb3e729` |
| Arabic model candidate | [tessdata_best 4.1.0](https://github.com/tesseract-ocr/tessdata_best/blob/4.1.0/ara.traineddata), SHA-256 `ab9d157d8e38ca00e7e39c7d5363a5239e053f5b0dbdb3167dde9d8124335896` |

The exact [PyPI 4.12.2 source distribution](https://pypi.org/project/mayan-edms/4.12.2/#files) matched its published SHA-256 `92c4cc44420742ed2caa1145dbfa68e8153d91d767bee6289cf6cba8208334a0`. Its version string and the SHA-256 hashes of the retention serializer, signature capture transformation, OIDC backend and Tesseract backend matched the image files. The release archive includes GPLv2 licence text. The Tesseract model repositories publish their model files under Apache 2.0. [Mayan installation documentation](https://docs.mayan-edms.com/chapters/docker/install_docker_compose.html)

## Storage, authorization and identity

- For an uploaded file, use `POST /api/v4/sources/{source_id}/actions/document_upload/execute/`. The multipart fields are `file` and `arguments` (a JSON object containing `document_type_id`, `language`, and `immediate_mode: true`). The first response can contain a document ID with no file. Poll for the file before verifying its checksum. `POST /documents/` created stubs even when given a multipart file. `POST /documents/upload/` is deprecated and documented in source for removal in Mayan 5.0. The token endpoint defaults to the browsable renderer unless the client requests `Accept: application/json`.
- `MAYAN_DOCUMENTS_FILE_STORAGE_BACKEND=storages.backends.s3.S3Storage` and `MAYAN_DOCUMENTS_FILE_STORAGE_BACKEND_ARGUMENTS` accepted the internal S3 endpoint, path addressing and dedicated `mayan-t3` bucket. The clean bucket started empty. An uncredentialed bucket request returned 403 after installing the proof S3 identity policy. The credentialed S3 listing and object readbacks matched the four PDF hashes returned by Mayan REST and the original fixture hashes. One independent S3 control object and a deliberate repeated English upload were also present. See `bucket-before.json`, `bucket-after.json` and `rest-evidence.json`.
- With a REST-created role and a grant on a single Document, a non-admin reader received 200 for file download, preview, version and OCR, and saw one authorized search result. An authenticated user without the grant received 404 on the four endpoints and zero results for the identical query. The admin saw two English search hits at that time. This verifies Mayan-side access control in the isolated proof. Genesis Application, Record, field and Partner authorization remains an integration test. See `acl-evidence.json` and `acl-reader-evidence.json`.
- REST creation with four explicit null retention values round-tripped to null. The model defaults `delete_time_period` to 30 and `delete_time_unit` to days. Verify all four values on create and reconcile drift. The document stub expiration and pruning settings are separate from file retention.
- Runtime settings resolved a synthetic OIDC client ID, RS256 and authorization URL using `MAYAN_AUTHENTICATION_BACKEND=mayan.apps.authentication_oidc.authentication_backends.AuthenticationBackendOIDC` and `MAYAN_AUTHENTICATION_BACKEND_ARGUMENTS` containing `oidc_rp_client_id`, `oidc_rp_sign_algo` and `oidc_op_authorization_endpoint`. This verified environment injection. A live Keycloak login and claim mapping remain to be tested.
- GnuPG 2.4.7 verified the synthetic detached document-file signature offline after REST import of the public key. The matching public-key fingerprint and signature ID appear in `gpg-evidence.json`. The private key stayed in the isolated container's temporary GnuPG directory. Mayan key records can hold imported key data, so grant key permissions deliberately.
- `signature_captures` has a document foreign key, document-scoped API routes and a converter paste transformation. It is suitable for a Mayan-native page decoration. Genesis needs its own Signature Record and new Signed Copy, with owner-scoped access to any reusable saved signature.
- The internal Docker network reported `Internal=true`; the Mayan container's external TCP probe returned `Network is unreachable` and had no default IPv4 route. The stack used cached images and the mounted models during execution. The relay is a proof harness component for browser access and does not forward connections initiated by Mayan.
- One idle snapshot put Mayan at 3.567 GiB of Docker-reported memory usage and 0.57% CPU. The initial corpus run sampled 3.989–4.301 GiB and 14.63–312.34% CPU across 33 samples covering upload, parsing, OCR and indexing. These are local Docker observations on a 23.47 GiB VM, with roughly 12 GiB available on the Windows host before startup. They are not capacity or throughput measurements.

## Arabic OCR and search

The English image-only PDF and the two searchable text PDF controls were found by body terms in about 7.8, 5.4 and 8.1 seconds in the first serial run. The Arial Arabic image-only PDF missed its query through 55.7 seconds and returned empty OCR even though Mayan set its document language to `ara`, the mounted Arabic pack was readable by the Mayan user, and no Tesseract backend exception was logged. The text Arabic PDF search already worked. Mayan's verified OCR manager passes the persisted document language to Tesseract through `-l`, using the same generated page image pipeline as the preview.

Controlled comparisons used the same engine and page content:

- The source Arial PNG is 1654×2339 RGB, white background, unrotated. The raster in its PDF is 200 ppi RGB, 8 bits per channel and JPEG-encoded. The Mayan preview was 2481×3509 RGB JPEG at 300 DPI. Both had visually intact Arabic text. The OCR process read the standard Tesseract data path `/usr/share/tesseract-ocr/5/tessdata`.
- With `tessdata_fast` and PSM 3, Tesseract recognized `البوصلة البنفسجية` in the raw PNG. The embedded JPEG extracted from the PDF misrecognized both words. A separate PDF with a losslessly encoded copy of the exact PNG preserved recognition when its raster was extracted. When Poppler rendered either PDF at 200 or 300 DPI to PNG, the fast model again returned empty. The failure therefore survives removal of JPEG compression and a return to the native source DPI. Merely switching the Mayan output from JPEG to PNG did not recover the Arial query with the fast model.
- On the exact failing Mayan JPEG, switching only to the pinned best model recovered `البوصلة البنفسجية`. At 300 DPI, PNG preserved the full target word on the separate Times New Roman fixture, which had been rendered at 120 DPI, slightly skewed, blurred, low contrast and JPEG compressed. The best model on the corresponding 300 DPI JPEG misread one letter of that target. The Tahoma fixture at native 200 DPI read the body line `مراجعة سجلات التداول` with best/PNG/PSM 3 but missed the unique target `المنارة`.
- The tested overlay mounts `tessdata_best` at the Arabic language path and sets `MAYAN_CONVERTER_GRAPHICS_BACKEND_ARGUMENTS` for 300 DPI PNG in Poppler and Pillow. With that overlay and default PSM 3, fresh serial uploads returned an Arabic search hit for Arial at **6.11 s**, degraded Times at **6.19 s**, and the English scan at **6.09 s**. These single-run latencies include file ingest, rendering, OCR, indexing and polling. See the individual `ocr-runtime-best*.pdf.json` files.
- In the four-at-once trial, the same overlay produced Arabic OCR on Arial and Times, but those new document IDs were absent from search within the 50 s window. English OCR was present but its new ID also missed in the batch trials. Earlier and later serial runs returned hits. Keep OCR text and index readiness separate in tests. A search-index rebuild was attempted as a diagnostic between the burst and serial trials, so the sequential positives do not isolate the effect of concurrency alone.
- A separate Mayan run with the same best-model and 300 DPI PNG overlay plus `MAYAN_OCR_BACKEND_ARGUMENTS` set to `{'tesseract_arguments_extra':['--psm','11']}` found Tahoma's target `المنارة` in 7.51 s (document 21). `compose.ocr-psm11.yml` and `ocr-runtime-besttahoma.pdf.json` reproduce that result. PSM 11 remains an alternate for sparse pages because it lowered recall for the other fixtures in the controlled renderer test.`n- A standalone crop, resize and threshold sweep and a horizontal line-segmentation trial did not yield a single settings-only configuration that recovered all fixed query terms. Best/PNG at PSM 11 recovered Tahoma's target in the renderer test, while PSM 11 degraded Arial and Times at the same DPI. Test larger synthetic and representative permitted scans before adopting a fallback segmentation pass. Preserve settings and source files when comparing results. See `ocr-matrix-corpus.jsonl`, `ocr-dpi.jsonl`, `ocr-segmentation.jsonl` and `ocr-lossless-control.txt`.

## Bilingual screens and feature coverage

The screenshot evidence uses the stock Mayan appearance. Login honored the browser language. The authenticated pages used the user's locale profile, so the test set Arabic and Cairo time explicitly. Both locales rendered correct root language and direction on the captured screens. The OCR page localized the sample timestamp from 8:51 a.m. UTC to 10:51 a.m. Cairo time. Metadata and tags accepted mixed Arabic and English values through REST and returned them byte-for-byte as text values. The Mayan GPG UI and Signature capture UI are distinct.

| Surface | Evidence and coverage |
| --- | --- |
| Login, home, document list and upload wizard | English LTR and Arabic RTL page captures. REST ingestion and file storage verified. |
| Preview and version history | Two locale captures and the ACL control. Preview decoded a shaped Arabic scanned page. |
| Document Types and retention | Two locale captures and null REST round-trip. Scheduled retention deletion was outside this proof. |
| Search and OCR | Two locale captures, text and image-only REST corpus, and separate Arabic OCR recovery and miss cases. |
| Metadata and tags | Two locale captures, with mixed-language REST create and readback recorded in `metadata-tags-evidence.json`. |
| GPG file signatures and Signature captures | Two locale captures. Offline detached GPG verification tested. Signature capture behavior confirmed from pinned code. |
| Document workflows and setup | Two locale captures. Workflow transition, escalation and condition structure read from the image and exact release source. |
| Email intake and sending, LDAP, Keycloak, webhooks, hardware scanning, local AI services | Separate services or hardware are required for operational tests. These were not provisioned in the proof. Internal mail relays, LDAP, Keycloak and local model endpoints can remain inside an offline site. Public cloud APIs and keyservers require a reachable network service. |
| Other installed Mayan features | The T1 inventory and the 91-app `locale-coverage.csv` record release coverage. Full operation and bilingual UI validation for every feature remain open. |

The package and image ship compiled `.mo` catalogs. The image has zero `.po` files, and GitLab returned HTTP 429 for the attempted source tag fetch. The 91-app CSV compares static Python gettext literals with the compiled `ar` and `ar_EG` catalogs. This gives a repeatable missing-message estimate, with Django templates, JavaScript, dynamic messages, translation quality and cross-app fallback outside the count. Examples include Documents 44/471, Appearance 15/42, Dynamic search 18/150, OCR 4/61, and Mailer 14/121. The same feature can have a translated title and untranslated detail text. The screenshot run also encountered an internal error when directly opening Advanced Search without its required search-model query parameter. Following the actual navigation URL in both locales worked.

## Mayan workflow boundary

The installed workflow model derives one current state from the latest transition, or the initial state, and evaluates conditions on that state's outgoing transitions. State actions and time-based escalations can also have conditions. This supports conditional paths and cycles with one active state per instance. A workflow template can render a read-only Graphviz diagram of its states and transitions. Editing is form-based. Parallel tokens, forks and joins are absent from this model. Mayan can manage its own document lifecycle, while Elsa alone advances a Genesis Workflow.
