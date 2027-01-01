# T25 acceptance on the frozen integration build

Tested locally on 2027-01-01 against `fb8f26017d7d47eb7ebd7459952dc6441c3afd58`. The [manual test guide](../testing/manual-test-guide.md) covers the repeatable Arabic and English checks. The disposable `egx-t25` project exposed only loopback ports. The application and fast suite used separate fresh databases on the disposable PostgreSQL instance. No manual permission grants were applied. The test used synthetic records, users and mail.

The images were pinned as specified in [Compose](../../compose.yml), including Mayan 4.12.2 at `sha256:03f7f43a686433e7dfc1151c3df37d8c376149e59b026008a5e846e578f03747`, SeaweedFS 4.57, ClamAV 1.5.5, Keycloak 26.8, and Mailpit. Mayan used its own PostgreSQL 14.15 and Redis 7.4.5. Evidence filenames below refer to the local `C:/Projects/t25-evidence` directory.

## Live verification

| Check | Observation | Evidence |
| --- | --- | --- |
| Fresh database | The standard bootstrap and migrations gave `egx_audit` and `egx_workflows` access to the email approval schema. The worker started and processed records. | `fresh-grants.log`, `live-stack.log` |
| Attachment and scanner | Both clean PDFs reached Stored. The SeaweedFS `mayan` bucket contained both originals and four signed outputs. The unsupported file returned 415. A DOCX containing the standard inert EICAR scanner fixture passed the type gate, was marked Infected by live ClamAV, had no Mayan document ID and was unavailable through Genesis. | `upload-browser.log`, `bucket-objects.json`, `committed-signatures.log` |
| OCR and authorization | The authorized user downloaded and previewed the Attachment, retrieved OCR text from an image-only PDF and found it by searching for `البوصلة`. The user without Record access got 404 for download, preview and OCR, and zero search results. After granting the same user Record read access with the Attachment field still hidden, the Record returned 200 while download, preview, OCR and search stayed denied. | `ocr-browser.log`, `field-denial.log` |
| In-app signatures | Tap with Draw, fixed position with Saved Signature Image, and last page with Draw each committed one Signed Copy and returned PDF bytes through Genesis. Each first submission returned 503. The same decision about two seconds later committed. | `placements-browser.log`, `signed-copy-browser.log`, `committed-signatures.log` |
| Mailpit and email approval | Arabic and English mail each had one Review and sign link and zero attachments. An anonymous browser got 401 before TOTP and could see the document after verification. English Draw Approve returned a receipt and a committed Signed Copy on the second attempt. Arabic Reject with a comment returned a receipt on the first attempt. | `email-browser.log`, `email-receipt-en.png`, `email-receipt-ar.png` |
| Signed PDF and audit | There were four committed operations, four `signature.recorded` events and two `email_approval.completed` events. All Signed Copy downloads matched their audit hashes. A direct readback from Mayan matched the original Genesis hash and the email Signed Copy's audited hash. The rendered email Signed Copy preserved the connected Arabic glyphs and displayed the drawn mark. | `signature-audit-hashes.log`, `signed-copy-browser.log`, `original-render.png`, `signed-email-render.png` |
| Creator publication and Elsa resume | The stock disclosure browser tests passed 2/2. A Creator designed and submitted a process in Studio, a reviewer published release 1, and Elsa resumed real instances through Return, Accept and Reject. Two instances reached Finished. The signing checks above used seeded task snapshots. The link between a signed decision and a real Elsa resume remains unverified in the live stack. | `real-workflow-en.log`, `elsa-resume-readback.log` |
| Email Designer | An administrator opened the real browser route in both languages with an API-created valid bilingual draft. Each language saved a draft (204), published it (204) and sent a test (202). Both messages arrived in Mailpit. | `designer-browser.log`, `designer-en.png`, `designer-ar.png` |
| Genesis API logging | Synthetic approval and assisted-setup URL markers were absent from the API log. The search for the native approval URL pattern returned zero matches. Ordinary requests produced log entries as a positive control. | `api-redaction.json` |
| Mayan Keycloak access | The frozen Compose configuration failed on the OIDC callback with public and internal authorities on different hosts. An isolated issuer-preserving proxy restored login in English and Arabic. The ordinary Mayan user received 404 for the Genesis-owned document in both sessions. Login showed Genesis branding and the corresponding LTR or RTL direction. | `mayan-diagnosis.log`, `mayan-discovery-issuers.log`, `mayan-issuer-control.log`, `mayan-ordinary-en-US.png`, `mayan-ordinary-ar-EG.png` |

## Failure classification

- **Product configuration, Mayan OIDC.** In the split-authority test Mayan's callback returned 500 because Keycloak rejected the internal UserInfo request with 401. The external discovery issuer used the browser host and the internal discovery issuer used the Compose service host. With the same image, account, client and isolated Keycloak, preserving the public authority through a temporary reverse proxy changed the callback to 302 and the home screen to 200. The proxy was used as a diagnostic control.
- **Product behavior, signing.** All four signing paths reproduced the same first-submit HTTP 503 `document_store_unavailable` on the live pinned stack, including both signature methods. The immediate repeat of the same decision after about two seconds succeeded in each case. The repeat produced one copy per task. The first-submit failure is still user-visible. A fifth diagnostic task reproduced the same failure. Immediately after the 503 PostgreSQL recorded `Reconciling`, `file_not_ready`, `upload_forwarded = true`, Mayan document ID 7 and no file ID. The same operation then committed with document ID 7 and file ID 7. The first response came from the handling at [Signatures.cs:1111](../../src/EgxGenesis.Modules.Records/Signatures.cs#L1111), where the new Mayan document exists before its file is ready. See `signature-diagnostic.log`.
- **Harness, disclosure browser entry point.** The first browser selection could not match English `Slug` in a previously Arabic test account. Setting both synthetic accounts to English through their normal BFF preferences and running the unmodified tests against the dedicated stack yielded 2/2 using production endpoints.
- **Harness, fast suite isolation.** Used Windows Git Bash and Git OpenSSL rather than WSL bash for the helper assertion. Pointed the DataSources fixture and all other database test fixtures to the dedicated 25432 loopback port. Allowed 250 connections on the disposable database for parallel xUnit collections. Ran shell-based Node test files serially to keep their fixed temporary HAProxy configuration paths separate. Local test-only edits supplied these settings and were excluded from the deliverable.

## Fast suite

The single full, isolated `scripts/test.sh` run exited **0**. Keycloak realm verification and the production Elsa routing check also passed.

| Phase | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Architecture | 7 | 0 | 0 |
| API (27m 26s) | 1,823 | 0 | 2 |
| Web (76 files) | 487 | 0 | 0 |
| Offline Form.io and report browser checks | 3 | 0 | 0 |
| Script and gateway checks | 40 | 0 | 0 |

The API skips were `Report_run_audited` and `Preview_reads_only_its_view`. The prior T12 Git Bash, DataSources probe port, PostgreSQL connection-slot and concurrent gateway-render failures did not recur in this corrected run. The gateway stage exercised live HAProxy requests and tested synthetic approval and enrollment markers against its logs. See `fast-suite.log` and `fast-suite.exit`.

## Acceptance

Hold acceptance for the tested Compose topology until the stock OIDC path signs in successfully and the first signature submission either succeeds or gives a supported pending state through committed completion. The live verification covers representative bilingual checks. Exhaustive Mayan feature coverage, CSP logging against the full stack, and a signed decision resuming an actual Elsa instance were outside the verified evidence of this run.

## After this run

The failures above were fixed afterwards (T26 and T28, up to `ac1b782`). On the final code: 1,826 API tests ran; 1,820 passed in one full run, 2 skipped, and the 6 failures were re-run and passed (5 were the isolated test setup, 1 was a real timing bug in the signing wait, fixed). Web 487, browser 3, script 40 and the Studio route check passed.

Still open:
- Setting up a signature step using only the screens, then publishing and starting it, is covered by automated tests (including the workflow file built on screen in T27) but was not repeated live in a browser.
- A finished workflow can still show "Suspended" in the instance list. The marking code is unchanged by this work.
