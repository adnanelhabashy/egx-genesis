---
status: proposed
---

# Dynamic API through a metadata dispatcher, not code generation

Application Endpoints are served under a reserved prefix (`/api/runtime/{appSlug}/v{major}/...`) by a dispatcher that looks up the active Release's route registry, then authenticates, validates, maps and dispatches to Elsa or a Data Operation. No C# source, controllers or assemblies are generated and no restart is needed on Publish. Elsa's own HTTP routing is not the public boundary, so security, versioning and documentation stay platform-owned. A custom ASP.NET Core `EndpointDataSource` remains the alternative if Phase 0 shows per-route framework metadata is required. Source: spec §16.2.3.
