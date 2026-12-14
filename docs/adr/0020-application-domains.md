---
status: accepted
---

# Each Application gets its own subdomain, with an optional custom domain

Every Application is served automatically on its own subdomain, `{slug}.<platform domain>`, covered by a wildcard certificate from EGX's internal certificate authority. The Admin may additionally map a custom domain (e.g. `hr.egx.com.eg`) to an Application. The design studio and the cross-application Task Inbox stay on the platform domain; Task Inbox items open on their Application's own domain. Keycloak single sign-on spans all domains, so users log in once.

Separate origins make the browser isolate each Application's cookies and storage, so a flaw in one Application's page cannot read another's session. This strengthens ADR-0012.

## Considered Options

- Path-based URLs on one domain with optional custom domains: all Applications share one browser origin.
- Mandatory custom domain per Application: setup and certificate work for every new Application.

## Consequences

Each custom domain needs a certificate, renewal, DNS and a registered Keycloak redirect URI, managed by the Admin. Session cookies must be host-only (never set on the parent domain), and cross-origin calls from Applications to platform APIs need an explicit CORS policy.

An Application's origin carries only that Application's Runtime: the Studio, Review and platform Admin pages redirect (308) to the platform domain, and their APIs answer 404 `platform_only` there, before authentication (#358).
