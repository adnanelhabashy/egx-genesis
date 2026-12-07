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
| Elsa / Elsa.Persistence.EFCore.PostgreSql | 3.7.1 | MIT | P1 Workflow execution and PostgreSQL persistence |
| DistributedLock.Core | 1.0.8 | MIT | P1 Elsa resume lock contention test (transitive) |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.0 | PostgreSQL Licence | P1 Elsa EF Core provider (transitive) |
| Elsa.Workflows.Api | 3.7.1 | MIT | P2 Elsa definitions REST API behind Keycloak (permission-checked) |
| Elsa.Studio (+ Core.BlazorServer, Shell, Dashboard, Workflows, Designer, Authentication.OpenIdConnect.BlazorServer) | 3.7.1 | MIT | P2 Elsa Studio host (ADR-0026); versions locked in `packages.lock.json` |
| MudBlazor / CodeBeam.MudBlazor.Extensions / Radzen.Blazor / BlazorMonaco | 9.0.0 / 9.0.0-rc.1 / 9.0.5 / 3.4.0 | MIT | P2 Elsa Studio UI (transitive; includes the MIT Monaco editor assets) |
| FastEndpoints (+ Security, Swagger) | 7.2.0 | MIT | P2 Elsa API endpoint permission enforcement (transitive) |
| CShells.AspNetCore / CShells.FastEndpoints | 0.0.14 | MIT | P2 Elsa 3.7.1 API plumbing (transitive) |
| Polly (+ Core, Extensions.Http) | 8.6.5 / 3.0.0 | BSD-3-Clause | P2 OIDC token refresh retries (transitive) |
| Refit / Blazored.LocalStorage, Blazored.FluentValidation / Jint / Acornima | 9.0.2 / 4.5.0, 2.2.0 / 4.4.2 / 1.2.0 | MIT, BSD-2-Clause, BSD-3-Clause | P2 Elsa Studio transitive dependencies |
| Microsoft.AspNetCore.SignalR.Common / WebUtilities | 10.0.15 | MIT | Pinned past GHSA-334f-vvp4-7g6p and GHSA-x33c-w48q-qrgc (transitive, direct pin) |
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
