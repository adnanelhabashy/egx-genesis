---
status: accepted
---

# Plugins extend EGX Genesis without uploading code at runtime

EGX Genesis is extended after the MVP in exactly two ways. A **Content Plugin** adds Definitions that an Application installs and activates like its own. A **Code Plugin** adds compiled .NET code that is built into the platform image by CI and enabled per Application. Nobody uploads code through the Studio or the UI: code enters the platform only through a reviewed, built and signed image.

## Plugin types

- **Content Plugin:** a package of Definitions only (Forms, Workflows, Pages, Grids, Dashboards, Reports, Rules, Data Models, Endpoints, Themes, Layout Templates, Menus), installed from an Application Package (#108) and activated by a Release (#165). It contains no compiled code and no secrets.
- **Code Plugin:** compiled .NET code built into the platform image by CI (#163), enabled per Application, contributing only to the four extension points below (#164). Its **Plugin Manifest** is a static JSON file with fields `id`, `version`, `licence`, `minimumPlatformVersion` and `contributions` (the #163 contract); it contains no secrets.

## Extension points

A Code Plugin contributes to these points and nothing else. Nothing else in the first version.

- **Activity:** an Elsa `Activity` registered through `AddPlatformActivities` (#173).
- **Connector:** an `IDataSourceConnector` implementation (#93).
- **Trusted Rule function:** a function registered in both the .NET and TypeScript Rule evaluators (ADR-0007); both implementations ship together.
- **Form component:** a Form.io component with a server-side contract (ADR-0003, ADR-0017).

## What a code plugin may never do

- Bypasses Records for Business Records. It calls IRecords (#172) only.
- Opens its own database connection to platform tables, or reads or writes the platform schema directly.
- Ships browser code that needs eval, new Function, custom script in Forms, or inline HTML/CSS (ADR-0003).
- Sets app.partner_mode or partner_owner_id; ApplicationScope (#220) and Records (#172) set them.

## Considered Options

- Allow runtime code upload from the Studio or the UI: rejected. Arbitrary code cannot be reviewed before Publish, has no CI build, SBOM or signature, would run with the platform's database credentials, and breaks "No arbitrary code outside Workflows".
- Browser plugin bundles with eval: rejected; Content Security Policy and ADR-0003 forbid eval and custom script in Forms.

## Consequences

- A Release pins each enabled Code Plugin by id and version; a running Workflow Instance keeps the version it started with.
- Every Code Plugin passes the ADR-0050 licence check and is added to docs/dependency-register.md before it is used.
- Enabling and disabling a plugin is audited as plugin.enabled and plugin.disabled (ADR-0023).
- A Code Plugin receives no database connection string, never sets app.partner_mode or partner_owner_id, and reaches data only through IRecords (#172) and IDataSourceConnector (#93).
