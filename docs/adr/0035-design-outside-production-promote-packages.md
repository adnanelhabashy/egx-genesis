---
status: accepted
---

# Design happens outside production; Releases are promoted as Application Packages

The design studio and Elsa Studio run only in development and test environments, against test Data Sources. A finished Release is exported as an **Application Package** (Definitions and manifest only: no credentials, no Business Records) and imported into test, then production. In production a Reviewer (or Admin) imports and Publishes the package; nobody designs there. Production runs the Runtime plus a minimal import-and-publish screen, with no studio and no Elsa Studio.

Elsa Studio allows code expressions (ADR-0026); keeping code-capable design tools away from production data removes the risk of a stolen Creator account running code next to live Disclosures, and prevents tests from touching real external systems.

## Considered Options

- Design directly in production: simplest, but code-capable tools sit next to live data.
- Design in production with a per-Application test runtime: design tools still in production.

## Consequences

- Package export/import moves from Future to MVP, including mapping each Data Source reference to the target environment's Data Source and validating compatibility before import.
- Four-eyes is still not required (ADR-0015), but every import and Publish in production is audited.
- Release numbering, Versions and pinning (ADR-0006) must survive export and import unchanged.
