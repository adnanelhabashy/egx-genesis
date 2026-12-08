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

## Phase 1 result: the login slice (issue #57)

The first BFF slice runs in the Api itself (the modular monolith of ADR-0001 — one process, so
no YARP proxying), against Keycloak 26.8, covered by `BffLoginTests` in the fast suite:

- ASP.NET Core's built-in `AddOpenIdConnect` + `AddCookie` (RFC 10017; no Duende.BFF, ADR-0050).
  .NET 10 uses PAR by default and Keycloak honours it; the authorization response arrives in
  `form_post` mode.
- The session cookie is `__Host-egxg.session`: host-only (no `Domain` attribute), HTTP-only,
  Secure, `SameSite=Lax`. Lax, not Strict: the first top-level navigation from the platform
  Task Inbox to `{slug}.<platform>` must carry the cookie instead of forcing an extra login
  redirect. Cross-site writes are stopped by the CSRF layer, not by SameSite alone.
- The browser cookie is an opaque key; the ticket — with the OIDC tokens — sits in the Access
  module's `access.bff_sessions` table (ASP.NET Core `ITicketStore`), protected with Data
  Protection. Logout deletes the row, so a stolen cookie dies with the session.
- CSRF on cookie-authenticated APIs: the built-in antiforgery token (`__Host-egxg.csrf` cookie,
  JS-readable, echoed in `X-CSRF-Token`) plus an Origin check, enforced by middleware on unsafe
  methods under `/api/*` and `/bff/logout`. Origin checking matters because Application
  subdomains share an eTLD+1 (ADR-0020).
- Single sign-on across `{slug}` subdomains works through top-level redirects: each subdomain
  holds its own host-only cookie; Keycloak's first-party session returns a fresh code without a
  credential form.
- Carried forward: OIDC back-channel logout with a session index by Keycloak `sid`, refresh-token
  renewal inside the session, and per-Application Keycloak clients when Applications are
  created (#59).
