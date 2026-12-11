---
status: accepted
---

# Infrastructure baseline and two licensing/network exceptions

| Need | Choice |
|---|---|
| Object storage | SeaweedFS (Apache-2.0), with Object Lock for the audit write-once fallback (ADR-0023). MinIO community edition was archived in April 2026 and is excluded. |
| Secrets | OpenBao (MPL-2.0). HashiCorp Vault (BSL) is excluded. |
| Cache | None for now; Valkey (BSD-3) if one is ever needed. |
| PostgreSQL HA | Patroni + pgBackRest (ADR-0044). |
| Gateway / WAF | NGINX + ModSecurity v3 + OWASP Core Rule Set v4. |
| Registry and supply chain | Harbor; cosign signing; Syft SBOMs; Grype/Trivy scanning. Every tool and image is mirrored internally and pinned by digest (Trivy itself was compromised in March 2026). |
| Observability | OpenTelemetry Collector, Prometheus, Grafana, Loki, Tempo. |

**Exception 1: AGPLv3 observability.** Grafana, Loki and Tempo are AGPLv3. Running them unmodified, internally and for staff only creates no source-publication duty, but it departs from the permissive-licence default. Needs legal sign-off; if refused, the free fallback is VictoriaMetrics, VictoriaLogs and Jaeger (ADR-0050).

**Exception 2: antivirus signature feed.** ClamAV signatures (ADR-0028) are downloaded by a mirror outside production (e.g. EGX's IT management zone); production pulls only from that internal mirror. Not needed if EGX's existing antivirus is used through ICAP. Production itself keeps no outbound internet access (ADR-0010).

## Consequences

Several licences in the research are marked unverified (OTel, cosign, Syft, Grype, HAProxy, Garage) and are re-checked in Phase 0.

**2026-12-07 (issue #52):** all six verified — OTel Collector, cosign, Syft and
Grype are Apache-2.0; HAProxy is GPL-2.0 (repository LICENSE); Garage is AGPLv3
per project documentation (HAProxy and Garage are not selected either way). No
choice changes. Details: [dependency-licence-audit](../research/dependency-licence-audit.md).

## Research

- [infra-licensing](../research/infra-licensing.md)

## Amendment (2026-12-11)

Observability is OpenTelemetry Collector plus VictoriaMetrics, VictoriaLogs, Jaeger, vmalert and Alertmanager (all Apache-2.0), with vmui dashboards. Grafana, Loki and Tempo are not used, so Exception 1 is closed. The choices for storage, secrets, HA, gateway and registry are unchanged.
