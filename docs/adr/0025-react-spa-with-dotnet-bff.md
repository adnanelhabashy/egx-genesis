---
status: accepted
---

# React single-page app built with Vite, with .NET as the backend-for-frontend

The frontend is React with TypeScript, built with Vite and served as static files; there is no Next.js and no Node.js server in production. .NET acts as the BFF, using ASP.NET Core's built-in OpenID Connect and cookie handlers (not the paid Duende.BFF, ADR-0050): it runs the Keycloak OIDC login and keeps tokens on the server, and the browser holds only a secure, HTTP-only, host-only session cookie (consistent with ADR-0020). The frontend ships as two bundles: **Runtime** (small, served on each Application's subdomain) and **Studio** (Form builder, Data Model designer, Rule editor, Page builder; served on the platform domain in dev and test only, ADR-0035; Workflows use Elsa Studio, ADR-0026), so Business Users never download Studio code.

EGX Genesis is an internal, authenticated tool whose screens are rendered from metadata in the browser, so server-side rendering and SEO bring no value, while a second server runtime would double on-prem operations for two developers.

## Considered Options

- Next.js (v0.3 spec §18): adds a Node.js tier and splits the session between two servers.

## Consequences

CSRF protection is required on cookie-authenticated APIs. Partner and system callers of Endpoints use bearer tokens, not the BFF session.
