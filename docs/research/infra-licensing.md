# On-prem infrastructure components and licensing

Research for issue #10. Checked 2026-12-06. Not legal advice: every pick still goes through the Phase 0 license gate (spec §18.2) and, for AGPL/BSL, EGX legal.

Context from accepted ADRs: offline, no outbound internet in production (ADR-0010); single-site HA with ≥2 app and ≥2 worker nodes, Patroni-style PostgreSQL failover, replicated object storage (ADR-0033); External Runtime behind a WAF (ADR-0027); ClamAV or ICAP scanning with an internal signature mirror (ADR-0028); audit copied to an external or write-once store (ADR-0023). ADR-0010 *favors* permissive licenses; it does not forbid copyleft.

## How to read the license column

- **Permissive** (Apache-2.0, MIT, BSD, MPL-2.0 file-level copyleft): no obligations for internal use beyond keeping notices.
- **AGPLv3**: obligations trigger only if EGX **modifies** the software **and** lets users interact with the modified version over a network (AGPLv3 §13). Running unmodified upstream builds internally creates no source-disclosure duty. Risk is policy, not law: some enterprises ban AGPL outright. ([AGPLv3 text](https://www.gnu.org/licenses/agpl-3.0.en.html))
- **BSL 1.1 (HashiCorp/IBM)**: source-available, not OSI. The Additional Use Grant allows production use and says internal use is not a "competitive offering"; each version converts to MPL-2.0 four years after release. ([Vault LICENSE](https://github.com/hashicorp/vault/blob/main/LICENSE), [Nomad LICENSE](https://github.com/hashicorp/nomad/blob/main/LICENSE))
- **Open core** (MIT core + proprietary `ee/`): fine if EGX uses only the MIT part; enterprise features need a paid license.

## Matrix

Weight: **L** = single binary/container, **M** = a few services or needs a quorum, **H** = needs a dedicated ops skill set.

### Object storage (ADR-0028 attachments, ADR-0033 replication, ADR-0023 write-once fallback)

| Component | License | Internal-use implications | Weight | Fit |
|---|---|---|---|---|
| MinIO (community) | AGPLv3 | **Repo archived 2026-04-25, "no longer maintained"; source only, no prebuilt binaries; legacy binaries get no updates.** ([repo](https://github.com/minio/minio)) Commercial product is AIStor (unverified pricing). | L–M | **Avoid.** No security fixes for an internet-fed upload path. |
| SeaweedFS | Apache-2.0 | None. An Enterprise Edition adds self-healing, custom erasure coding, EC repair. ([repo](https://github.com/seaweedfs/seaweedfs)) | M | **Lead candidate.** S3 API with versioning, **Object Lock**, lifecycle, bucket policies, SSE-S3/KMS/C. |
| Garage | AGPLv3 (from project repo; LICENSE page blocked our fetch, re-verify) | AGPL, unmodified use is fine. | L | **Weak fit.** No versioning, no Object Lock, no bucket policies, no server-side encryption. ([S3 compatibility](https://garagehq.deuxfleurs.fr/documentation/reference-manual/s3-compatibility/)) Built for geo-distributed second-hand hardware, not a DC. |
| Ceph RGW | LGPL-2.1/3 (unverified this session) | None in practice. | **H** | Most capable (Object Lock, multisite), but Ceph is a storage platform; only if EGX already runs Ceph. |

Object Lock matters: it is the cheapest way to meet ADR-0023's "write-once storage" fallback if EGX has no SIEM.

### Secret store (Secret References, spec invariant "secrets by reference only")

| Component | License | Internal-use implications | Weight | Fit |
|---|---|---|---|---|
| HashiCorp Vault ≥1.15 | BSL 1.1, licensor IBM | Internal production use allowed by the grant; not open source; future terms are IBM's call. | M | Works, but BSL conflicts with ADR-0010's preference. |
| OpenBao | MPL-2.0, open governance under OpenSSF/LF ([repo](https://github.com/openbao/openbao)) | None. | M | **Lead candidate.** Vault API-compatible fork, so .NET Vault clients work. Needs unseal strategy (HSM or manual/Shamir) and its own HA (integrated Raft). |
| Infisical | MIT core, `ee/` proprietary ([LICENSE](https://github.com/Infisical/infisical/blob/main/LICENSE)) | Check which features (e.g. HA, audit, SSO) sit in `ee/`. | M | Possible, but needs Postgres + Redis and audit is likely `ee/`. |
| Docker/Swarm secrets, k8s Secrets | Apache-2.0 | None. | L | Fine for bootstrap credentials (DB password, OpenBao token). Not a substitute for rotation/audit of Connector secrets. |

### Cache (spec §18: optional, add only on measured need)

| Component | License | Implications | Weight | Fit |
|---|---|---|---|---|
| Redis ≤7.2 | BSD-3 | — | L | Old line, avoid for new work. |
| Redis 7.4–7.x | RSALv2 / SSPLv1 (since March 2024) | Not OSI. | L | Avoid. |
| Redis ≥8.0 | RSALv2 / SSPLv1 / **AGPLv3** option (announced 2025-05-01) ([Redis blog](https://redis.io/blog/agplv3/)) | AGPL as above. | L | Acceptable under AGPL, but no reason to prefer it. |
| Valkey | BSD-3, LF Projects ([repo](https://github.com/valkey-io/valkey)) | None. | L | **Lead candidate** if a cache is ever needed. Wire-compatible with Redis clients (StackExchange.Redis). |

### Observability

| Component | License | Implications | Weight | Fit |
|---|---|---|---|---|
| OpenTelemetry Collector | Apache-2.0 (unverified this session, CNCF) | None. | L | **Use.** Single ingest point; also the natural place to fork logs to the SIEM. |
| Prometheus | Apache-2.0 (CNCF) | None. | L | **Use** for metrics at this scale. |
| Grafana, Loki, Tempo | AGPLv3 since 2021-04-20 ([Grafana licensing](https://grafana.com/licensing/)) | Unmodified internal use: no disclosure duty. Grafana UI is staff-only, never exposed through the External gateway. | M | **Use, unmodified**, with legal sign-off on AGPL. |
| Mimir | AGPLv3 ([LICENSE](https://github.com/grafana/mimir/blob/main/LICENSE)) | Same. | M–H | Not needed; Prometheus suffices for a few nodes. |
| SigNoz | MIT core + proprietary `ee/` ([LICENSE](https://github.com/SigNoz/signoz/blob/main/LICENSE)) | Check what is `ee/` (SSO, RBAC likely). | M (ClickHouse) | Alternative all-in-one; ClickHouse is extra ops weight. |

### Orchestration without full Kubernetes (ADR-0033: ≥2 app + ≥2 worker nodes)

| Component | License | Implications | Weight | Fit |
|---|---|---|---|---|
| Docker Compose | Apache-2.0 | None. | L | Single host only; no cross-node failover. Good for dev and for stateful hosts. |
| Docker Swarm (Moby) | Apache-2.0 | Mirantis says Swarm is "fully supported through at least 2030" in MKE 3 (2025-07-01) ([Mirantis](https://www.mirantis.com/blog/mirantis-guarantees-long-term-support-for-swarm/)). Upstream community activity is low (unverified). | L–M | Simplest multi-node option with Compose files. |
| Nomad ≥1.7 | BSL 1.1, IBM | Internal use allowed; same BSL concerns as Vault. | M | Avoid for license and skills reasons. |
| k3s | Apache-2.0 (unverified this session, CNCF) | None. | M | Real Kubernetes, air-gap install documented by the project; unlocks CloudNativePG. Needs k8s skills. |
| OpenShift | Red Hat subscription (OKD is the Apache-2.0 upstream) | Paid. | H | Only if EGX already runs it. |

Choosing between Swarm and k3s is an ops-staffing decision, not a license one: raise it as a stakeholder decision rather than settling it here.

### PostgreSQL HA (ADR-0033)

| Component | License | Implications | Weight | Fit |
|---|---|---|---|---|
| Patroni | MIT ([repo](https://github.com/patroni/patroni)) | None. | M | **Use** on VMs/Swarm. Needs a DCS: etcd (3 nodes), Consul, ZooKeeper or Kubernetes; Raft mode exists. |
| pgBackRest | MIT; v2.60.1 released 2026-11-16 ([repo](https://github.com/pgbackrest/pgbackrest)) | None. Crunchy Data now listed as a *past* sponsor; watch maintenance funding. Security note "Weak Encryption Subkeys and Salts" 2026-10-04: pin a fixed version. | L | **Use** for PITR backups (RPO 15 min) to the second location; can target S3. |
| CloudNativePG | Apache-2.0 (CNCF; unverified this session) | None. | M | Only if k3s is chosen; replaces Patroni. |

### Antivirus for uploads (ADR-0028)

| Component | License | Notes |
|---|---|---|
| ClamAV | GPL-2.0 (run as a separate daemon, no linking, so no obligation on platform code) | Offline update options from the vendor ([private mirror docs](https://docs.clamav.net/appendix/CvdPrivateMirror.html)): (1) `cvdupdate` serving CVD + CDIFF to clients via `DatabaseMirror`; (2) a mirror running `freshclam`, clients use `PrivateMirror` with `ScriptedUpdates no`; (3) an HTTP caching proxy. The official CDN rate-limits CVD downloads per IP. Mirror web server must support HTTP Range requests. The mirror host needs an allowlisted outbound path (or sneakernet), which is an exception to "no outbound" that must be explicit. |
| ICAP to existing EGX AV | Vendor | Preferred if it exists (ADR-0028); confirm on the deployment ticket. |

### Reverse proxy and WAF (ADR-0027)

| Component | License | Notes |
|---|---|---|
| OWASP CRS v4 | Apache-2.0 | The rule set; works with both engines below. |
| ModSecurity v3 + nginx connector | Apache-2.0, now under OWASP | Trustwave sponsorship ended 2024-07-01 ([repo](https://github.com/owasp-modsecurity/ModSecurity)). Most widely deployed path, but community-funded now. |
| Coraza | Apache-2.0, OWASP Production project ([repo](https://github.com/corazawaf/coraza)) | "100% compatible" with CRS v4. Connector maturity: Caddy stable (needs maintainer), Envoy/proxy-wasm stable, **HAProxy SPOA experimental, nginx (libcoraza) experimental**. |
| NGINX (open source) | BSD-2 | Mature; pair with ModSecurity connector. |
| HAProxy (community) | GPL-2.0 (unverified this session) | Strong rate limiting; WAF only via experimental Coraza SPOA or HAProxy Enterprise (paid). |
| Traefik Proxy | MIT ([repo](https://github.com/traefik/traefik)) | No built-in WAF in OSS (WAF is a Traefik Hub/plugin matter, unverified). |

Lowest-risk External gateway today: **NGINX + ModSecurity v3 + CRS v4**, or **Envoy + coraza-proxy-wasm + CRS v4**. Plus the pen test ADR-0027 already requires.

### Supply chain with GitLab CI, offline

| Component | License | Notes |
|---|---|---|
| Harbor | Apache-2.0, CNCF graduated ([repo](https://github.com/goharbor/harbor)) | Offline installer; replication between registries; pluggable scanners; stores cosign/Notation signatures as OCI artifacts. Release artifacts cosign-signed from v2.15.0. Good as the single internal image registry and mirror of upstream images. |
| GitLab container + package registry | Included in GitLab (CE is MIT) | Already owned by EGX. Adequate for NuGet/npm packages built in-house; less suited as an upstream mirror. |
| Nexus Repository Community Edition | Free but capped: **40,000 components, 100,000 requests/day**; new components blocked when exceeded; replaces legacy OSS ([Sonatype](https://help.sonatype.com/en/ce-onboarding.html)) | A full npm + NuGet mirror can approach the cap. Budget for Pro or use alternatives (unverified: Verdaccio for npm, BaGetter for NuGet). |
| cosign (Sigstore) | Apache-2.0 (unverified this session) | Use key-pair signing (key in OpenBao) with no Rekor/Fulcio, since public transparency logs need internet. |
| Notation (Notary Project, CNCF) | Apache-2.0 (unverified this session) | X.509-based, fits an internal PKI; alternative to cosign. Pick one. |
| Syft | Apache-2.0 (unverified this session) | SBOM (SPDX/CycloneDX); offline. |
| Grype | Apache-2.0 (unverified this session) | Needs its vulnerability DB mirrored internally. |
| Trivy | Apache-2.0 | **Supply-chain compromise 2026-03-19 to 03-23**: v0.69.4 binary/images, Docker Hub v0.69.5/0.69.6, trivy-action ≤0.34.2 tags. Safe: v0.69.2/0.69.3, trivy-action v0.35.0. ([GHSA-69fq-xp46-6x23](https://github.com/aquasecurity/trivy/security/advisories/GHSA-69fq-xp46-6x23)) Usable, but only from a pinned, signature-verified copy in Harbor; DB must be mirrored. |

Lesson from the Trivy incident applies to every tool here: import upstream binaries/images once, verify signatures and digests, then consume only from the internal mirror by digest.

## Recommended baseline (for Phase 0 confirmation)

SeaweedFS · OpenBao · Valkey (only if needed) · OTel Collector + Prometheus + Grafana/Loki/Tempo (unmodified, AGPL sign-off) · Swarm or k3s (stakeholder decision) · Patroni + etcd + pgBackRest · ClamAV via internal mirror (or ICAP) · NGINX + ModSecurity + CRS v4 · Harbor + GitLab registry · cosign or Notation (offline keys) · Syft + Grype/Trivy with mirrored DBs.

## ADRs touched

- **ADR-0033**: "replicated object storage" is still achievable, but not with MinIO community. No change to the ADR needed; the choice must not default to MinIO.
- **ADR-0023**: write-once fallback needs Object Lock, which rules out Garage.
- **ADR-0010**: "favors permissive licenses" is in tension with Grafana/Loki/Tempo (AGPL) and HashiCorp (BSL). Both are avoidable or need a recorded exception.
- **ADR-0028**: a ClamAV mirror needs an outbound or sneakernet feed, an explicit exception to "no outbound internet".
- **ADR-0027**: WAF must use a mature connector; Coraza on HAProxy/nginx is still experimental.

## Open items / not verified

- Licenses marked "unverified this session" are from prior knowledge, not re-read today (web limits hit mid-session).
- Garage LICENSE page blocked automated fetch.
- MinIO AIStor licensing and pricing not checked.
- Bitnami's 2025 catalog change (fewer free images) may affect Postgres/Valkey images: not checked; build from official images.
- Whether EGX has a SIEM, ICAP AV, Ceph or OpenShift already: deployment ticket.
