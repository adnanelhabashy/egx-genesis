---
status: accepted
---

# External Applications publish their Runtime to the internet through a hardened gateway

An Application can be marked **External** by the Admin. Only the Runtime (Forms, Task Inbox, pages) of External Applications is published to the public internet, through a hardened gateway with a WAF, rate limiting and TLS. Partner Users log in through Keycloak with mandatory multi-factor authentication. The design studio, Elsa Studio, internal Applications, workers, Elsa and databases stay unreachable from outside.

This partially reverses ADR-0019 and ADR-0010: a disclosure system must be reachable by every listed company, and many have no leased line or VPN to EGX. Partner Endpoints still use private links only (ADR-0019); production still has no outbound internet dependency.

## Considered Options

- Private links only for company users: every listed company would need a VPN.
- Both private links and internet: two paths to secure for little gain.

## Consequences

- Needs stakeholder sign-off: it changes EGX's network posture. The sign-off is tracked in issue #33; external enablement waits for it (#76 delivered the gateway, TLS and the MFA policy it governs).
- A penetration test of the External Runtime is required before go-live.
- Partner Users of External Applications see only their own Partner's records (ADR-0022) and only their own Human Tasks.
- The cross-application Task Inbox on the platform domain is not exposed externally; Partner Users use the Task Inbox inside the External Application's own domain.

## Implementation (2026-12-14, #76)

- `deploy/gateway/` is the first gateway: nginx with ModSecurity and OWASP CRS v4, TLS terminated there, deny-by-default. It routes only `/signin-oidc`, `/signout-callback-oidc`, `/bff/*`, `/runtime/*`, `/assets/*`, `/healthz`, the Runtime client routes and the Runtime API prefixes; the platform domain has no server block, and Keycloak is served on its own host with only `/realms/egx-genesis/*` and `/resources/*`.
- The gateway marks its requests `X-Egx-Edge: gateway`. The API reads that header only from `Edge:GatewaySources` (comma-separated CIDRs) checked against the address the connection arrived from, captured before `X-Forwarded-*` is honoured; it answers 404 `external_application_only` for the platform domain and for any Application whose `external` flag is false.
- The realm's browser flow `browser-partner-mfa` requires OTP when the user has a `partner_id` attribute and refuses the staff role `egx-admins`, which the directory sync maps from the `/egx-admins` group (#222). The dev realm assigns the role to nobody, so the same realm still serves internal sign-in.
- Provisioning, HA and hardening remain in #110 and #222; Partner scoping is #77 and the Partner flow is #85.

## Amendment (2026-12-11)

Partner Users require MFA in every environment; the realm flow enforces it at login and the gateway refuses a session without it. The same MFA rule applies to Admin, Reviewer and Creator per the ADR-0015 amendment. EGX staff may use the internet path only when their role is explicitly allowed on the Application; the default is refuse.
