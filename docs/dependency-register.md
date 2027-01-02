# Dependency register

Every dependency, its pinned version (or digest) and its licence, as required by
ADR-0050. **Add a row before adding any dependency.** Spec §6 Phase 0 applies:
re-check the licence against the exact version at add time.

The harness records resolved versions in `compose.yml`, `web/package-lock.json` and
the .NET `packages.lock.json` files. "Source (mirror)" is the canonical upstream;
per ADR-0010 and ADR-0046 everything is imported once into an internal mirror
(Harbor for images, the GitLab package registry for NuGet/npm) and consumed from
there by digest; a tool that has not been imported yet carries a version pin now,
and its digest is recorded at first import into the mirror.

Audit of every ADR-named dependency (including the ones ADR-0046 left unverified):
2026-12-07, see [dependency-licence-audit](../research/dependency-licence-audit.md).

## In the repository today

### Backend (NuGet)

| Dependency | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| .NET SDK / ASP.NET Core | 10.0.x | MIT | Microsoft build feeds | Backend API and test hosts |
| Elsa + Elsa.Persistence.EFCore.PostgreSql | 3.7.1 | MIT | nuget.org | Production worker Workflow execution and PostgreSQL persistence (#64, proven in P1 and P3) |
| Npgsql | 10.0.3 | PostgreSQL | nuget.org | PostgreSQL driver (EgxGenesis.Persistence, Access module BFF session store, Audit module, P1/P8 spikes) |
| Microsoft.Data.SqlClient | 8.0.0 | MIT | nuget.org | SQL Server Data Source driver for Data Operations (#94, ADR-0024) |
| MailKit / MimeKit | 5.1.1 / 5.1.1 | MIT | nuget.org | SMTP relay client for the SMTP Connector (#94, ADR-0024); MimeKit is MailKit's message parser (transitive of MailKit, referenced explicitly for message building) |
| Microsoft.Bcl.Cryptography | 10.0.16 | MIT | nuget.org | Transitive of MimeKit 5.1.1, pinned explicitly above the GHSA-jhxf-6qff-p2jg DoS fix (10.0.15 and below affected) |
| Oracle.ManagedDataAccess.Core | 23.26.401 | Oracle Free Distribution, Hosting, and Use Terms and Conditions (FUTC) — free of charge, not open source; recorded ADR-0050 exception for the Oracle Data Source (ADR-0024) | nuget.org | Oracle Data Source driver for Data Operations (#93) |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.0 | PostgreSQL | nuget.org | Elsa EF Core provider (transitive) |
| DistributedLock.Core | 1.0.8 | MIT | nuget.org | P1 Elsa resume-lock contention test (transitive) |
| Microsoft.OpenApi | 2.13.1 | MIT | nuget.org | OpenAPI 3.1 documents for runtime Endpoints (P8) |
| Swashbuckle.AspNetCore.SwaggerUI | 10.3.1 | MIT | nuget.org | Bundled (offline) Swagger UI (ADR-0010) |
| ClosedXML | 0.105.1 | MIT | nuget.org | P9 server-side Excel export (ADR-0043, ADR-0050; EPPlus/Aspose excluded) |
| ClosedXML.Parser | 2.0.0 | MIT | nuget.org | P9 ClosedXML formula parser (transitive) |
| DocumentFormat.OpenXml / DocumentFormat.OpenXml.Framework | 3.1.1 | MIT | nuget.org | P9 Excel workbook package writing (transitive) |
| ExcelNumberFormat | 1.1.0 | MIT | nuget.org | P9 Excel cell formatting (transitive) |
| RBush.Signed | 4.0.0 | MIT | nuget.org | P9 ClosedXML range indexing (transitive) |
| SixLabors.Fonts | 1.0.0 | Apache-2.0 | nuget.org | P9 ClosedXML font metrics (transitive) |
| System.IO.Packaging | 8.0.1 | MIT | nuget.org | P9 Open XML package handling (transitive) |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.15 | MIT | nuget.org | API smoke tests |
| Microsoft.Extensions.TimeProvider.Testing | 10.0.0 | MIT | nuget.org | FakeTimeProvider for BFF session revalidation, idle-timeout and cleanup tests (#192) |
| xunit | 2.9.3 | Apache-2.0 | nuget.org | .NET tests |
| Xunit.SkippableFact | 1.5.23 | MIT | nuget.org | [SkippableFact] tests skipped without the Telerik mirror (#118; 1.5.0 resolves to 1.5.23) |
| xunit.runner.visualstudio | 3.1.x | Apache-2.0 | nuget.org | xunit VSTest adapter |
| Microsoft.NET.Test.Sdk | 17.14.x | MIT | nuget.org | .NET test runner |
| coverlet.collector | 6.0.4 | MIT | nuget.org | .NET coverage |
| NetArchTest.Rules | 1.3.2 | MIT (repo LICENSE; not embedded in the nuspec) | nuget.org | #55 architecture tests enforcing the ADR-0001 module seams |
| Mono.Cecil | 0.11.3 | MIT | nuget.org | #55 NetArchTest IL reader (transitive) |
| Microsoft.Extensions.Hosting | 10.0.15 | MIT | nuget.org | #55 worker generic host |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.15 | MIT | nuget.org | #55 module registration seam (`Add<Module>Module`) |
| Microsoft.Extensions.Configuration.Abstractions | 10.0.15 | MIT | nuget.org | #166 secret references (`ConfigurationSecretStore`) and `Directory:*` settings |
| Elsa.Workflows.Api, Elsa.Api.Client, Elsa.Expressions.JavaScript, Elsa.SasTokens | 3.7.1 | MIT | nuget.org | P2 workflow definitions API and Studio client |
| Elsa.Tenants.AspNetCore | 3.7.1 | MIT | nuget.org | #65 server-side Application tenant resolution for Elsa Studio and its API |
| Elsa.Studio and Elsa.Studio.* packages | 3.7.1 | MIT | nuget.org | P2 Studio shell, designer, server host and OIDC integration. Exact package names in the Studio host lockfile |
| MudBlazor / CodeBeam.MudBlazor.Extensions / Radzen.Blazor / BlazorMonaco | 9.0.0 / 9.0.0-rc.1 / 9.0.5 / 3.4.0 | MIT | nuget.org | P2 Studio UI. BlazorMonaco bundles MIT Monaco editor assets |
| FastEndpoints (+ Core, Attributes, JobQueues, Messaging, Messaging.Core, Security, Swagger) | 7.2.0 | MIT | nuget.org | P2 API routing, binding and authorization. Some already resolve through P1 |
| CShells.AspNetCore / CShells.FastEndpoints | 0.0.14 | MIT | nuget.org | P2 Elsa API integration |
| CShells.Abstractions | 0.0.21 | MIT | nuget.org | Resolved in the Phase 0 test graph after adding P3 scheduling |
| Polly / Polly.Core / Polly.Extensions.Http | 8.6.5 / 8.6.5 / 3.0.0 | BSD-3-Clause | nuget.org | P2 OIDC token refresh retries |
| Refit, Refit.HttpClientFactory | 9.0.2 | MIT | nuget.org | P2 Elsa Studio HTTP clients |
| Blazored.LocalStorage / Blazored.FluentValidation | 4.5.0 / 2.2.0 | MIT | nuget.org | P2 Studio state and validation |
| Jint / Acornima | 4.4.2 / 1.2.0 | BSD-2-Clause / BSD-3-Clause | nuget.org | P2 Elsa expression support |
| Elsa.Workflows.Runtime.Distributed | 3.7.1 | MIT | nuget.org | Production worker distributed Workflow runtime (#64, proven in P3) |
| DistributedLock.Postgres / DistributedLock.FileSystem | 1.3.0 / 1.0.3 | MIT | nuget.org | Production worker PostgreSQL advisory locks and Elsa's transitive default lock provider |
| Elsa.Scheduling / Elsa.Scheduling.Quartz / Elsa.Scheduling.Quartz.EFCore.PostgreSql | 3.7.1 | MIT | nuget.org | Production worker clustered Workflow timers (#64, proven in P3) |
| Quartz (+ Serialization.Json, Extensions.Hosting, Extensions.DependencyInjection) | 3.15.1 | Apache-2.0 | nuget.org | P3 clustered Quartz job store on PostgreSQL |
| AppAny.Quartz.EntityFrameworkCore.Migrations / AppAny.Quartz.EntityFrameworkCore.Migrations.PostgreSQL | 0.5.1 | MIT | nuget.org | P3 Quartz schema migrations (transitive) |
| Elsa.Resilience / Elsa.Resilience.Core | 3.7.1 | MIT | nuget.org | P3 scheduling resilience (transitive) |
| Polly.Extensions | 8.6.5 | BSD-3-Clause | nuget.org | P3 Elsa resilience (transitive) |
| Open.Linq.AsyncExtensions | 1.2.0 | MIT | nuget.org | P3 distributed runtime (transitive) |
| Microsoft.AspNetCore.Authentication.OpenIdConnect, Authorization, Components (base, Analyzers, Authorization, CustomElements, Forms, Web), Http.Connections (Client, Common), Metadata, SignalR (Client, Client.Core, Protocols.Json) | 10.0.3 | MIT | nuget.org | P2 Studio authentication, Blazor and SignalR client; OpenIdConnect also the Api's BFF login (#57, ADR-0025); JwtBearer validates Service Identity tokens (#89, ADR-0032) |
| Microsoft.Extensions.Http, Http.Polly, Validation, Microsoft.JSInterop | 10.0.3 | MIT | nuget.org | P2 Studio HTTP clients, validation and interop |
| Microsoft.Extensions.Localization, Localization.Abstractions | 10.0.1 | MIT | nuget.org | P2 Studio localization |
| Microsoft.AspNetCore.SignalR.Common, WebUtilities, Connections.Abstractions, Microsoft.Extensions.Features, Microsoft.Net.Http.Headers | 10.0.15 | MIT | nuget.org | P2 Studio host. SignalR.Common and WebUtilities pinned past GHSA-334f-vvp4-7g6p and GHSA-x33c-w48q-qrgc |
| Microsoft.AspNetCore.App.Internal.Assets | 10.0.10 | MIT | nuget.org | P2 Blazor bootstrap script, served locally by the Studio host |
| Playwright / Playwright Core | 1.65.1 | Apache-2.0 | nuget.org / npmjs | P2 browser integration tests |
| Chromium headless shell | 159.0.8154.6 (Playwright revision 1255) | BSD-3-Clause and bundled third-party notices | npmjs + Playwright CDN → internal mirror | P2 test browser |
| Shouldly | 4.3.0 | BSD-3-Clause | nuget.org | Test assertions (chosen over AwesomeAssertions, issue #52); package added at first use |
| OpenTelemetry | 1.22.0 | Apache-2.0 | nuget.org | #186 traces and metrics SDK |
| OpenTelemetry.Extensions.Hosting | 1.22.0 | Apache-2.0 | nuget.org | #186 host wiring for the OTel SDK |
| OpenTelemetry.Exporter.OpenTelemetryProtocol | 1.22.0 | Apache-2.0 | nuget.org | #186 batched OTLP gRPC exporter (`OpenTelemetry:OtlpEndpoint`) |
| OpenTelemetry.Instrumentation.AspNetCore | 1.21.0 | Apache-2.0 | nuget.org | #186 ASP.NET Core request spans |
| OpenTelemetry.Instrumentation.Http | 1.21.0 | Apache-2.0 | nuget.org | #186 outbound HTTP client spans |
| OpenTelemetry.Instrumentation.Runtime | 1.21.0 | Apache-2.0 | nuget.org | #186 runtime metrics |

Third-party transitive packages, all verified on nuget.org 2026-12-07:
FastEndpoints (MIT), FluentValidation (Apache-2.0), NJsonSchema + NSwag (MIT),
Humanizer.Core (MIT), YamlDotNet (MIT), Newtonsoft.Json (MIT), Scrutor (MIT),
Cronos (MIT), System.Linq.Dynamic.Core (Apache-2.0), ZstdSharp.Port (MIT),
Snappier (BSD-3-Clause), ThrottleDebounce (Apache-2.0),
LinqKit.Core (MIT), JetBrains.Annotations (MIT),
Namotion.Reflection (MIT), IronCompress (Apache-2.0, aloneguid — not Iron Software), ShortGuid (MIT per repo LICENSE; the nuspec omits the
licence element). Full graph: `src/EgxGenesis.Api.Tests/packages.lock.json`.

Assertion library decision (ADR-0050, issue #52 update): **Shouldly** (row above);
AwesomeAssertions (Apache-2.0, FluentAssertions 7 fork) is the recorded fallback.

### Frontend (npm)

| Dependency | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| React / react-dom | 19.3.1 | MIT | npmjs | Web UI |
| pdfjs-dist | 6.5.438 | Apache-2.0; bundled character maps and Foxit fonts BSD-3-Clause, Liberation fonts GPL-2.0 with font exceptions, JBIG2 decoder BSD-3-Clause, OpenJPEG decoder BSD-2-Clause (licence texts ship next to the files) | npmjs | Draws the PDF to sign in the browser when no archive system does (ADR-0060), offline-bundled |
| @formio/js | 5.7.3 | MIT | npmjs | P4 Form.io OSS builder + renderer (ADR-0003), offline-bundled |
| bootstrap | 5.3.3 | MIT | npmjs | P4 Form area styling, official RTL build (ADR-0021); matches @formio/js's own CDN pin |
| @fontsource/noto-sans-arabic | 5.3.1 | OFL-1.1 | npmjs | P4/P9 bundled Arabic Theme font (ADR-0021) |
| @tanstack/react-table | 9.3.1 | MIT | npmjs | P9 grid headless core (ADR-0043); v9 `useTable` API |
| echarts | 6.1.0 | Apache-2.0 | npmjs | P9 charts (ADR-0043); ships an Arabic locale, bundled offline |
| @puckeditor/core (Puck) | 0.24.2 | MIT | npmjs | P9 page editor (ADR-0043), the audited rename of @measured/puck; `no-external.css` build avoids its Inter-font CDN import |
| tailwindcss / @tailwindcss/vite | 4.3.5 / 4.3.5 | MIT | npmjs | P5 design system utility CSS, compiled statically by Vite (#360, ADR-0043) |
| shadcn/ui (CLI; source copied into `web/src/ui/components/`) | 4.24.1 | MIT | npmjs → repo source | P5 accessible components on Radix UI, vendored as source (#360, ADR-0043) |
| radix-ui | 1.8.4 | MIT | npmjs | P5 headless accessible primitives behind shadcn/ui (Dialog, Select, Tabs, DropdownMenu, Checkbox) (#360) |
| lucide-react | 1.91.0 | ISC | npmjs | P5 bundled SVG icons for shadcn/ui, no CDN (#360) |
| class-variance-authority | 0.7.1 | Apache-2.0 | npmjs | P5 shadcn/ui variant definitions (`cva`) (#360) |
| clsx | 2.1.1 | MIT | npmjs | P5 conditional class joining for `cn()` (#360) |
| tailwind-merge | 3.7.3 | MIT | npmjs | P5 Tailwind class conflict merging for `cn()` (#360) |
| decimal.js | 10.6.0 | MIT | npmjs | Exact decimal arithmetic in the TS Rule evaluator (ADR-0007) |
| Vite | 8.4.x | MIT | npmjs | Web build |
| TypeScript | 7.0.x | Apache-2.0 | npmjs | Web type checking |
| oxlint | 1.94.x | MIT | npmjs | Web linting |
| vitest | 5.1.x | MIT | npmjs | Web tests |
| jsdom | 31.x | MIT | npmjs | Web test DOM |
| @testing-library/react | 16.3.3 | MIT | npmjs | Web component tests |
| axe-core | 4.14.1 | MPL-2.0 | npmjs | WCAG 2.2 AA browser checks in CI (#180) |
| @vitejs/plugin-react | 6.3.x | MIT | npmjs | Vite React plugin |
| @types/node, @types/react, @types/react-dom | 26.x / 19.x | MIT | npmjs | TypeScript type definitions |

The [npm lockfile](../web/package-lock.json) records 357 resolved package entries
with exact versions and licence metadata. It includes MIT, Apache-2.0, ISC,
0BSD, BSD-2-Clause, BSD-3-Clause, MPL-2.0, BlueOak-1.0.0, OFL-1.1, Unlicense, WTFPL
and CC0-1.0. Some upstream declarations need clarification from package text:

| Dependency | Version | Verified licence |
|---|---|---|
| @formio/bootstrap / @formio/core | 4.0.6 / 2.9.3 | MIT |
| @formio/text-mask-addons / @formio/vanilla-text-mask | 3.8.0-formio.4 / 5.1.1-formio.1 | Unlicense |
| browser-cookies | 1.2.0 | Unlicense (metadata uses “Unlicence”) |
| dialog-polyfill | 0.5.6 | BSD-3-Clause (metadata says “BSD”) |
| dom-set / spark-md5 | 1.1.1 / 2.0.2 | WTFPL-2.0 |
| DOMPurify | 3.5.1 | Apache-2.0 or MPL-2.0 |
| jstimezonedetect | 1.0.7 | MIT (see the package’s LICENCE.txt) |
| string-hash | 1.1.3 | CC0-1.0 |

### Images and local tooling

| Dependency | Version / digest | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| PostgreSQL | 19-alpine @ `sha256:cac45fb483caee3668946088a1c0532db89d5285c28dbfeac889b4068296e06f` | PostgreSQL | Docker Hub → Harbor | Platform database (dev compose) |
| pgcrypto | bundled with the PostgreSQL image (contrib) | PostgreSQL | ships in the postgres image | `digest()` for the audit hash chain (ADR-0023, issue #58) |
| Keycloak | 26.8 @ `sha256:b12c63c23040beff917078db3d32acfefae21383dc96362cd4b47dd7a9e3ec43` | Apache-2.0 | quay.io → Harbor | Identity provider (ADR-0014); tag is rolling, hence digest pin |
| ClamAV | 1.5.5 @ `sha256:cc5dfc094ba3afcec914ce00a860e9263d24ac6625131fc69c943cdd2bae5f56` | GPL-2.0 (separate daemon, not linked) | Docker Hub → Harbor; signatures from internal mirror (ADR-0010) | Attachment scanning (ADR-0028, gate P10); official image is amd64-only, Rosetta on dev Macs |
| OpenBao | 2.7.3 @ `sha256:ba4b133eb9586630024e71a617e66f37f29cc3534cdd46a6233e098ceded8dc9` | MPL-2.0 | quay.io → Harbor | Secret store behind Data Source references (#246); dev-mode profile only, production custody #230 |
| Docker Engine + Compose plugin | 29.x / v5 | Apache-2.0 | docker.com | Local containers (ADR-0044); Docker Desktop stays banned (ADR-0050) |
| HAProxy | 3.2-alpine @ `sha256:7c37838c41c055e5105217cd118c26274a698c00d4a68c0b26271277f25c6b61` | GPL-2.0 | Docker Hub → Harbor | Internal load balancer with active health checks and drain (ADR-0052) |
| NGINX | 1.29-alpine @ `sha256:5616878291a2eed594aee8db4dade5878cf7edcb475e59193904b198d9b830de` | BSD-2-Clause | Docker Hub → Harbor | Serves the static Runtime and Studio bundles |
| nginx + ModSecurity + OWASP CRS v4 | `owasp/modsecurity-crs:nginx-alpine` @ `sha256:71cbbab40a2a69236822a0e9efe622c8fc8fafdc5d5807a8c4f690dfb3c67aeb` | nginx BSD-2-Clause, ModSecurity Apache-2.0, CRS Apache-2.0 | Docker Hub → Harbor | The internet gateway's WAF (#76, ADR-0027); the tag is rolling, hence the digest pin |
| .NET SDK / ASP.NET runtime | 10.0 @ `sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff` / `sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5` | MIT | MCR → Harbor | Builds and runs the API and worker images |
| Node.js | 24-alpine @ `sha256:c20202e30389495313c0525dea9595a486ff2b09dda6bdf40bf95706e2498a54` | MIT | Docker Hub → Harbor | Builds the frontend bundles inside their images |

## Pinned for build phases (verified 2026-12-07)

### UI (ADR-0043, ADR-0003)

| Dependency | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| @puckeditor/core (Puck) | 0.24.2 | MIT | npmjs | Page and Dashboard builder |
| @tanstack/react-table | 9.3.1 | MIT | npmjs | Headless grid |
| @tanstack/react-virtual | 3.14.32 | MIT | npmjs | Grid virtualisation |
| echarts | 6.1.0 | Apache-2.0 | npmjs | Charts, Arabic locale + ARIA |
| shadcn/ui (+ radix-ui 1.8.4) | CLI 4.24.1; source in `web/src/ui/components/` | MIT | npmjs → code copied into repo | Design system, RTL (ADR-0021); added in #360 |
| @formio/js | 5.7.3 | MIT | npmjs | Form renderer only; premium components excluded (ADR-0050) |
| ClosedXML | 0.105.1 | MIT | nuget.org | Server-side Excel export |

### Infrastructure (ADR-0046)

| Dependency | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| SeaweedFS | 4.57 @ `sha256:ac75168c58bd25cb9a01ae7e41647373c53a20894ed5696f3aa2d17f12a29e6f` | Apache-2.0 | GitHub releases → Harbor | Private Attachment object storage (ADR-0028, #79); Object Lock for the audit fallback (ADR-0023) |
| OpenBao | 2.7.3 | MPL-2.0 | openbao.org → Harbor | Secrets by reference |
| Valkey | only if a cache is measured necessary | BSD-3-Clause | — | Optional cache |
| Patroni (`patroni[psycopg3,etcd3]`) | 4.1.5 | MIT | PyPI | PostgreSQL HA (ADR-0033, issue #227), in `deploy/images/postgres.Dockerfile` |
| psycopg + psycopg-binary | 3.3.10 (resolved at image build) | MIT | PyPI → Harbor | Patroni PostgreSQL driver (transitive) |
| python-etcd | 0.4.5 (resolved at image build) | MIT | PyPI → Harbor | Patroni etcd v3 client (transitive) |
| etcd | 3.6.17 @ `sha256:316f5d367455f75a327f9dc72f669cbf645651859fa2e272f692a1f2dee6f5c9` | Apache-2.0 | quay.io/coreos/etcd → Harbor | Patroni DCS on the database hosts (ADR-0044, issue #227) |
| pgBackRest | 2.60.1 | MIT | pgbackrest.org | PITR backups; maintenance-funding watch (see audit §7) |
| NGINX (open source) | 1.30.7 | BSD-2-Clause | nginx.org | External gateway (ADR-0027) |
| ModSecurity v3 + nginx connector | 3.0.17 + 1.0.4 | Apache-2.0 | GitHub → Harbor | WAF engine |
| OWASP CRS | v4.30.0 (LTS branch 4.25.x) | Apache-2.0 | coreruleset.org | WAF rule set |
| ClamAV | 1.5.5 | GPL-2.0 (separate daemon, no linking) | clamav.net → internal signature mirror | Attachment scanning (ADR-0028) |
| HAProxy (community) | verified 2026-12-07, not selected | GPL-2.0 (repository LICENSE) | haproxy.org | WAF/gateway alternative; NGINX chosen (ADR-0046) |
| Garage | verified 2026-12-07, not selected | AGPLv3 per project documentation (LICENSE fetch blocked twice) | garagehq.deuxfleurs.fr | Object-storage alternative; SeaweedFS chosen (ADR-0046) |

### Supply chain and observability (ADR-0046)

| Dependency | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| Harbor | 2.15.5 | Apache-2.0 | goharbor.io | Internal registry; ≥ 2.15.3 for CVE-2026-92770 |
| cosign | 3.1.6 | Apache-2.0 | GitHub releases → Harbor | Image signing, offline keys; ≥ 3.0.6 for CVE-2026-39395 |
| Syft | 1.57.2 | Apache-2.0 | GitHub releases → Harbor | SBOMs |
| Grype | 0.122.1 | Apache-2.0 | GitHub releases → Harbor | Vulnerability scanning, mirrored DB |
| Trivy | 0.77.0 | Apache-2.0 | GitHub releases → Harbor | Scanner; internal mirror only (Mar 2026 compromise) |
| gitleaks | 8.30.1 | MIT | GitHub releases → internal mirror; GitHub CI downloads the pinned release (SHA-256 verified in the script), GitLab sets `GITLEAKS_BIN` to the mirror | CI secret scanning and the one-off history scan (#193) |
| OpenTelemetry Collector | 0.166.0 | Apache-2.0 | GitHub releases → Harbor | Telemetry ingest |
| Prometheus | 3.16.0 | Apache-2.0 | prometheus.io → Harbor | Metrics |
| Grafana / Loki / Tempo | 13.3.2 / 3.7.8 / 3.1.0 | AGPLv3 — exception 1 in ADR-0046, unmodified, staff-only; legal sign-off = issue #36 | grafana.com → Harbor | Dashboards, logs, traces |
| VictoriaMetrics / VictoriaLogs / Jaeger | pinned at fallback | Apache-2.0 | — | AGPL-refusal fallback stack (ADR-0050) |

### Code Plugins

Every Code Plugin's manifest licence must be on ADR-0050's allowlist
(`scripts/check-plugin-licences.sh`), and every third-party package it depends on is
listed above before the plugin is added.

| Plugin | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| egx.audit-note (`EgxGenesis.SamplePlugin`) | 1.0.0 | MIT | this repository | #163 sample Code Plugin proving the manifest, registry, per-Application enablement, Publish pins and Activity execution. Depends only on Elsa 3.7.1 and platform projects listed above; no extra package |
| money-round (`plugins/money-round/plugin.json`) | 1.0.0 | MIT | this repository | #237 built-in trusted Rule function `egx_money_round`; no assembly or extra package |
| egx.stars (`plugins/stars/plugin.json`) | 1.0.0 | MIT | this repository | #238 built-in Stars Form component; ships in the browser bundles, no package |

### Identity, reporting, documents, fonts

| Dependency | Version | Licence | Source (mirror) | Used for |
|---|---|---|---|---|
| Keycloak (production) | 26.8.x (pin exact patch at deploy) | Apache-2.0 | quay.io → Harbor | Identity provider; community build, not Red Hat subscription (ADR-0050) |
| Telerik Reporting (Telerik.Reporting, Telerik.Reporting.Services.AspNetCore, Telerik.WebReportDesigner.Services, Telerik.WebReportDesigner.Blazor) | 20.3.26.1216 | Commercial — ADR-0051 exception (EGX-owned, renewal 2029-04-15); key never in repo (ADR-0039) | Telerik NuGet feed → internal mirror | Reports on Reporting Views; REST service, web report designer and PDF rendering (XLSX uses ClosedXML: Telerik.Reporting.OpenXmlRendering 20.3.26.1216 targets DocumentFormat.OpenXml 2.7.2 and fails to load against 3.1.1) |
| @progress/telerik-react-report-viewer / @progress/telerik-jquery-report-viewer | 32.26.1216 | Commercial — ADR-0051 exception (EGX-owned) | npmjs → bundled by Vite | Offline Runtime Report viewer (`ReportViewer.tsx`) |
| jquery | 3.7.1 | MIT | npmjs; vendored in `src/EgxGenesis.StudioHost/wwwroot/vendor/` | Local jQuery for the Studio Telerik web report designer (never loaded from a CDN) |
| Telerik.Licensing | 1.12.2 | Commercial — Telerik Reporting dependency (ADR-0051 exception) | nuget.org | Telerik Reporting licence validation (transitive) |
| SkiaSharp | pinned at add | MIT | nuget.org | Image processing if needed (ADR-0050); not added in T8 (PDFsharp pages + signature image stamp only) |
| PDFsharp | 6.2.4 | MIT | nuget.org | T8 Signature Step (ADR-0060): imports original PDF pages (Arabic text preserved) and stamps the signature PNG onto a server-produced Signed Copy; original unchanged. PDFsharp 6.5+ (AGPL), PdfKit/QuestPDF/iText excluded; PdfPig is not added to the product. Migration/upgrade check first |
| System.Security.Cryptography.Pkcs | 10.0.16 | MIT | nuget.org | Pinned above the 8.0.1 that PDFsharp 6.2.4 asks for, which has GHSA-846f-f764-76mx (high) and GHSA-2fmv-rv2c-59x7 |
| Mapperly / Corvus.JsonSchema / YARP | pinned at add | Apache-2.0 / Apache-2.0 / MIT | nuget.org / npmjs | Mapping / JSON Schema / BFF proxy, only if needed (ADR-0050) |
| IBM Plex Sans Arabic / Noto Sans Arabic | pinned at add | OFL-1.1 | google/fonts → bundled | Bilingual fonts, bundled locally (ADR-0010) |

## Excluded paid traps

Per ADR-0050 (kept there, not repeated): Form.io File component and premium
libraries, Duende.BFF, EPPlus, Aspose, MassTransit v9+, MediatR 13+, AutoMapper 15+,
FluentAssertions 8+, QuestPDF, iText, ImageSharp, AG Grid Enterprise, MUI X
Pro/Premium, Highcharts, HashiCorp Vault (BSL), MinIO, JsonSchema.Net, Red Hat
Keycloak subscription, Docker Desktop, commercial Arabic fonts.

## Open follow-ups

- AGPL observability stack legal sign-off: issue #36.
- pgBackRest maintenance funding: watch item (ADR-0046), revisit before Phase 3.
- Adopt Shouldly in the .NET test project when the first assertion-library use
  lands (decision recorded above; no package added yet).
- EGX Telerik licence scope (developers + embedded web designer): spec §11, its own
  ticket before report design work.
