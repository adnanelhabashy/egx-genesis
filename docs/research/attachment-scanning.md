# Attachment scanning — Phase 0 gate P10 results

Issue #51 · Follow-up #136 · ADR-0028 · Spike: `src/EgxGenesis.Api.Tests/Spikes/Attachments/` · Verdict: **PASS**

## What was proved

Against the real ClamAV container (official `clamav/clamav` 1.5.5, digest-pinned, INSTREAM over TCP 3310):

| Acceptance criterion | Test | Observation |
|---|---|---|
| Renamed executable rejected by content signature | `A_renamed_executable_is_rejected_by_content_signature` | The harness’s managed API executable (PE format) named `board-resolution.pdf` returns 415. A truncated ZIP named `truncated.docx` also returns 415. Neither reaches quarantine. |
| Not downloadable before a clean scan | `A_file_cannot_be_downloaded_before_a_clean_scan` | 403 `PendingScan` while the scan is in flight (deterministic scan hold — warm clamd answers in ~8 ms); after the verdict, 200 with byte-identical content |
| EICAR caught and isolated | `An_EICAR_file_is_caught_and_isolated` | EICAR in a PDF content stream → `Eicar-Signature FOUND`, status `Infected`, file retained in quarantine, download 403 forever |
| Scanner outage fails closed | `A_scan_outage_leaves_the_attachment_unopenable` | After a completed connection failure, the Attachment remains quarantined with `PendingScan` and `scanFailed: true`. Download returns 403. |

The Office package test checks the package relationship, declared main content type, and main XML root. It accepts DOCX and XLSX and rejects PowerPoint, missing package metadata, and a mismatched main part. The 10 MiB size limit returns 413 for an oversized PDF.

Failure of the P10 gate blocks External Applications (architecture §7). The outage test supplies evidence for the gate by proving that a failed scan leaves the individual Attachment unopenable.

## clamd protocol facts (why there is no client dependency)

A standalone INSTREAM exchange uses the following framing.

1. Send the NUL-terminated command `zINSTREAM\0`.
2. Send the payload as 4-byte **big-endian** length-prefixed chunks (64 KiB each works).
3. Terminate with a zero length.
4. Read the NUL-terminated verdict. Standalone INSTREAM closes the connection after replying. The client requires the NUL terminator, limits the reply size, and uses a 15-second deadline for the whole exchange. A close before the terminator is a scan failure. [ClamAV protocol](https://docs.clamav.net/manual/Usage/ClamdProtocol.html#reading-replies)

The client uses the .NET standard library. ClamAV is GPL-2.0 and runs as a separate daemon. Its unauthenticated TCP port is published on loopback for the development harness.

## Findings and surprises

- **ClamAV scans parsed content, not raw bytes everywhere.** The EICAR string hidden in a PDF *comment* (outside any content stream) is **not** detected; the same string inside a content stream is. Signature scanning is not a sandbox — the quarantine-until-clean ordering is the real control, and the open ICAP question (spec §11: does EGX have an antivirus/sandbox gateway?) stays relevant for defense in depth.
- **Verdict names differ by carriage**: bare EICAR → `Eicar-Test-Signature`; inside a PDF stream → `Eicar-Signature`. Assertions should match on the family, not the exact string.
- **Warm-scan speed breaks naive test design.** A warm clamd verdict arrives in ~8 ms — faster than a follow-up HTTP request, so "unopenable before the verdict" needs a test-controlled scan hold to be observable deterministically.
- **The official clamav image is amd64-only** (manifest list has no arm64 entry): on Apple Silicon dev machines it runs under Rosetta (`platform: linux/amd64`); CI is amd64 anyway.
- **Signature freshness**: the dev container runs freshclam at start (outbound fetch — acceptable for a dev harness). Production must point freshclam at the internal mirror (ADR-0010), as the dependency register records.
- First ClamAV start downloads signatures: ~1–2 minutes before the healthcheck passes; `docker compose up -d --wait clamav` gates on it.

## Scope left to later phases (by design)

- Object storage: the spike quarantines to a temp directory with an Application-scoped prefix; Phase 3 uses real private object storage (SeaweedFS per the architecture spec) with authorized download Endpoints.
- Registry/metadata: in-memory in the spike; Phase 3 owns the real Attachment records.
- Uploader notification of infected files: the spike surfaces the verdict via status; the product path (ADR-0028 "the uploader is told") lands with the Form component in Phase 3.
