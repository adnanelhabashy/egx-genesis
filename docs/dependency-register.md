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
