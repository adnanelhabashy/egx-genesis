# Dependency licence and version audit

Resolves #52. Checked 2026-12-07 against nuget.org registration and flat-container
APIs, the npm registry, Docker Hub and Quay tag APIs, GitHub release/license APIs and
vendor sites. Not legal advice: the Phase 0 licence gate (spec §6 Phase 0) re-checks every
licence against the exact version at add time, and EGX legal signs off the AGPL
exception (issue #36).

Method:

- **npm graph** (155 packages, 156 lock entries including the root): licences read from `web/package-lock.json` metadata.
  All permissive: MIT 111, Apache-2.0 25, MPL-2.0 12 (all `lightningcss` platform
  binaries), ISC 2, BSD 3, BlueOak-1.0.0 1 (`lru-cache`), plus the root project entry.
  No GPL/AGPL/SSPL/BSL/commercial packages anywhere in the web dependency graph.
- **NuGet graph** (94 packages, from `src/EgxGenesis.Api.Tests/packages.lock.json`):
  every non-Microsoft package checked on nuget.org today; results in
  `docs/dependency-register.md`. All permissive. Two metadata gaps: `ShortGuid` ships
  no `<license>` element in its nuspec (MIT per its repository LICENSE) and
  `DistributedLock.Core`'s row in the register notes its MIT licence from the repo.
- **Images** in `compose.yml`: digests captured from Docker Hub / Quay on 2026-12-07
  and pinned in `compose.yml` (supply-chain note in ADR-0046).
- **ADR-named tools** (Elsa, Form.io, Puck, TanStack, ECharts, shadcn/ui, Keycloak,
  Patroni, pgBackRest, SeaweedFS, OpenBao, NGINX/ModSecurity/CRS, Harbor, cosign,
  Syft, Grype/Trivy, OTel, Grafana stack, ClamAV, HAProxy, Garage, Microsoft.OpenApi):
  version and licence verified per row in the register. The licences ADR-0046 marked
  "unverified this session" are now verified: OTel Collector Apache-2.0 (CNCF),
  cosign Apache-2.0, Syft Apache-2.0, Grype Apache-2.0, HAProxy GPL-2.0 (repository
  LICENSE; GitHub auto-detection reports NOASSERTION), Garage AGPLv3 per project
  documentation (LICENSE fetch blocked a second time; Garage is not selected anyway).

## Findings and surprises

1. **No new licence conflicts.** Everything selected passes ADR-0050 (no licence
   keys, revenue caps, per-developer fees or field-of-use limits). The only copyleft
   in the selected set is the already-recorded AGPLv3 observability exception
   (Grafana 13.3.2 / Loki 3.7.8 / Tempo 3.1.0), pending EGX legal sign-off — tracked
   as issue #36. ClamAV is GPL-2.0 run as a separate daemon (no linking).
2. **Keycloak's `26.8` tag on quay.io is a rolling tag** (re-pushed 2026-12-07, the
   day of this audit). `compose.yml` now pins both images by digest so dev and CI
   always pull exactly the audited bits.
3. **SeaweedFS had a rough 2026** (S3 copy-source path traversal fixed in 4.34,
   SFTP empty-password bypass fixed in 4.46/4.55, IAM access fixed in 4.24). Pin
   ≥ 4.55.0; it sits on the internet-fed upload path, so staying current matters.
4. **Harbor CVE-2026-92770** (scanner-credential extraction) affects ≤ 2.15.2; pin
   2.15.5.
5. **Trivy** remains usable only per ADR-0046's rule: import once into the internal
   mirror, verify, consume by digest. The March 2026 compromise hit exactly the
   v0.69.4–0.69.6 range; pin 0.77.0 with the vulnerability DB mirrored.
6. **cosign** needs ≥ 3.0.6 (CVE-2026-39395 attestation-verification bypass); pin
   3.1.6. Offline key-pair signing per the existing research (no Rekor/Fulcio).
7. **pgBackRest** released 2.60.1 on 2026-11-16, but funding/maintainer concerns
   reported in 2026 persist (per `infra-licensing.md`). MIT licence is unaffected;
   keep the ADR-0046 watch item and have a second tool evaluated before Phase 3
   depends on PITR backups.
8. **Elsa** is at 3.10.3 while the register pins the 3.7.1 the P1 spike verified —
   fine (MIT); re-pin deliberately, not by accident, when Elsa is integrated.
9. **Assertion library (issue update):** both candidates pass ADR-0050. Chosen
   **Shouldly 4.3.0** (BSD-3-Clause): stable 4.x line, small intention-revealing
   API, no fork lineage. AwesomeAssertions (Apache-2.0, FluentAssertions 7 fork)
   stays the documented fallback.
10. **UI open items closed:** `@tanstack/react-virtual` 3.14.32 is MIT (was
    unverified in `ui-licensing.md`); `@formio/js` renderer 5.7.3 is MIT — the
    premium "Library License" applies only to Form.io premium components, which
    ADR-0050 already excludes (File component → our own Attachment component).

## Supply-chain rule (restated from ADR-0046)

Import upstream binaries/images into the internal mirror once, verify signatures and
digests, then consume only from the mirror, pinned by digest. The Trivy incident is
the worked example of what happens when a tool is consumed straight from a moving
tag.

## ADRs touched

- **ADR-0046**: the "unverified" licences are verified in this audit; no change to
  any choice. pgBackRest maintenance watch stays open.
- **ADR-0050**: Shouldly chosen for test assertions; recorded in the register.
- **ADR-0051**: Telerik Reporting recorded as the exception; packages come from an
  internal mirror of the Telerik NuGet feed, licence key lives only on developer
  machines and CI secrets (ADR-0039). Nothing Telerik is committed to this repository.
