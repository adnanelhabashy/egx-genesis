# Dependency register

Every dependency, its version and its licence, as required by ADR-0050. Add a row before adding
any dependency. The harness records versions in `compose.yml`, `web/package-lock.json`
and the .NET project files. The .NET tests lock the resolved NuGet graph in `packages.lock.json`.

| Dependency | Version | Licence | Used for |
|---|---|---|---|
| .NET SDK / ASP.NET Core | 10.0.x | MIT | Backend API |
| xunit | 2.9.x | Apache-2.0 | .NET tests |
| xunit.runner.visualstudio | 3.1.x | Apache-2.0 | xunit VSTest adapter |
| Microsoft.NET.Test.Sdk | 17.14.x | MIT | .NET test runner |
| coverlet.collector | 6.0.x | MIT | .NET coverage |
| Npgsql | 10.0.3 | PostgreSQL Licence | PostgreSQL driver for the P1 and P6 spikes |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.x | MIT | API smoke tests |
| Microsoft.OpenApi | 2.13.1 | MIT | OpenAPI 3.1 document generation for runtime Endpoints (ADR-0008) |
| Swashbuckle.AspNetCore.SwaggerUI | 10.3.1 | MIT | Bundled (offline) Swagger UI for the per-Release OpenAPI documents (ADR-0008, ADR-0010) |
| Elsa / Elsa.Persistence.EFCore.PostgreSql | 3.7.1 | MIT | P1 Workflow execution and PostgreSQL persistence |
| DistributedLock.Core | 1.0.8 | MIT | P1 Elsa resume lock contention test (transitive) |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.0 | PostgreSQL Licence | P1 Elsa EF Core provider (transitive) |
| Elsa.Workflows.Api, Elsa.Api.Client, Elsa.Expressions.JavaScript, Elsa.SasTokens | 3.7.1 | MIT | P2 workflow definitions API and Studio client |
| Elsa.Studio and Elsa.Studio.* packages | 3.7.1 | MIT | P2 Studio shell, designer, server host and OIDC integration. Exact package names in the Studio host lockfile |
| MudBlazor / CodeBeam.MudBlazor.Extensions / Radzen.Blazor / BlazorMonaco | 9.0.0 / 9.0.0-rc.1 / 9.0.5 / 3.4.0 | MIT | P2 Studio UI. BlazorMonaco bundles MIT Monaco editor assets |
| FastEndpoints (+ Core, Attributes, JobQueues, Messaging, Messaging.Core, Security, Swagger) | 7.2.0 | MIT | P2 API routing, binding and authorization. Some already resolve through P1 |
| CShells.AspNetCore / CShells.FastEndpoints (+ Abstractions) | 0.0.14 | MIT | P2 Elsa API integration |
| Polly / Polly.Core / Polly.Extensions.Http | 8.6.5 / 8.6.5 / 3.0.0 | BSD-3-Clause | P2 OIDC token refresh retries |
| Refit, Refit.HttpClientFactory | 9.0.2 | MIT | P2 Elsa Studio HTTP clients |
| Blazored.LocalStorage / Blazored.FluentValidation | 4.5.0 / 2.2.0 | MIT | P2 Studio state and validation |
| Jint / Acornima | 4.4.2 / 1.2.0 | BSD-2-Clause / BSD-3-Clause | P2 Elsa expression support |
| Elsa.Workflows.Runtime.Distributed | 3.7.1 | MIT | P3 distributed workflow runtime (per-instance locks, deduplicated bookmark queue) |
| DistributedLock.Postgres / DistributedLock.FileSystem | 1.3.0 / 1.0.3 | MIT | P3 PostgreSQL advisory locks for Elsa's distributed runtime (FileSystem is the transitive default provider) |
| Elsa.Scheduling / Elsa.Scheduling.Quartz / Elsa.Scheduling.Quartz.EFCore.PostgreSql | 3.7.1 | MIT | P3 clustered timers (elsa-extensions repo, pinned in lockstep with core) |
| Quartz (+ Serialization.Json, Extensions.Hosting, Extensions.DependencyInjection) | 3.15.1 | Apache-2.0 | P3 clustered Quartz job store on PostgreSQL |
| AppAny.Quartz.EntityFrameworkCore.Migrations.PostgreSQL | 0.5.1 | MIT | P3 Quartz schema migrations (transitive) |
| Open.Linq.AsyncExtensions | 1.2.0 | MIT | P3 transitive of the distributed runtime |
| Microsoft.AspNetCore.Authentication.OpenIdConnect, Authorization, Components (base, Analyzers, Authorization, CustomElements, Forms, Web), Http.Connections (Client, Common), Metadata, SignalR (Client, Client.Core, Protocols.Json) | 10.0.3 | MIT | P2 Studio authentication, Blazor and SignalR client |
| Microsoft.Extensions.Http, Http.Polly, Validation, Microsoft.JSInterop | 10.0.3 | MIT | P2 Studio HTTP clients, validation and interop |
| Microsoft.Extensions.Localization, Localization.Abstractions | 10.0.1 | MIT | P2 Studio localization |
| Microsoft.AspNetCore.SignalR.Common, WebUtilities, Connections.Abstractions, Microsoft.Extensions.Features, Microsoft.Net.Http.Headers | 10.0.15 | MIT | P2 Studio host. SignalR.Common and WebUtilities pinned past GHSA-334f-vvp4-7g6p and GHSA-x33c-w48q-qrgc |
| Microsoft.AspNetCore.App.Internal.Assets | 10.0.10 | MIT | P2 Blazor bootstrap script, served locally by the Studio host |
| Playwright / Playwright Core | 1.65.1 | Apache-2.0 | P2 browser integration tests |
| Chromium headless shell | 159.0.8154.6 (Playwright revision 1255) | BSD-3-Clause and bundled third-party notices | P2 test browser |
| React / react-dom | 19.x | MIT | Web UI |
| decimal.js | 10.6.x | MIT | Exact decimal arithmetic in the TypeScript Rule evaluator (ADR-0007); no JS floating point for money |
| Vite | 8.x | MIT | Web build |
| TypeScript | 7.x | Apache-2.0 | Web type checking |
| oxlint | 1.x | MIT | Web linting |
| vitest | 5.x | MIT | Web tests |
| jsdom | 31.x | MIT | Web test DOM |
| @testing-library/react | 16.x | MIT | Web component tests |
| @types/node, @types/react, @types/react-dom | 26.x / 19.x | MIT | TypeScript type definitions |
| @vitejs/plugin-react | 6.x | MIT | Vite React plugin |
| PostgreSQL | 19 (alpine) | PostgreSQL Licence | Platform database |
| Keycloak | 26.8 | Apache-2.0 | Identity provider (ADR-0014) |
| Docker Engine + Compose plugin | 29.x / v5 | Apache-2.0 | Local containers (ADR-0044) |

Pending Phase 0 decisions: Shouldly vs AwesomeAssertions (ADR-0050), and re-verification of the
licences marked unverified in ADR-0046.
