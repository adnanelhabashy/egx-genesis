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
  Secure, `SameSite=Lax`. Each Application has its own cookie and the server binds its
  session to the Application host.
- The browser cookie is an opaque key. The protected ticket lives in the migration-owned
  `access.bff_sessions` table and expires after eight hours. Row-level security scopes each
  transaction to the opaque session key. Logout revokes the BFF ticket
  and initiates Keycloak logout with a client ID, so Keycloak can confirm it without sending
  an ID token through the browser.
- CSRF uses an HTTP-only antiforgery cookie and a separate request token returned by
  `/bff/csrf`. Unsafe API requests send the token in `X-CSRF-Token`; Sign out is a top-level
  form POST so the browser follows Keycloak's end-session redirect, and sends the same token
  in the form field. If an Origin is present, its scheme, host and port must match the request.
- The BFF serves a small authenticated profile page at the login landing URL. The React
  Runtime bundle will render Application screens.
- Single sign-on across `{slug}` subdomains works through top-level redirects: each subdomain
  holds its own host-only cookie; Keycloak's first-party session returns a fresh code without a
  credential form.
- Carried forward: OIDC back-channel logout with a session index by Keycloak `sid`, refresh-token
  renewal inside the session, and per-Application Keycloak clients when Applications are
  created (#59).
