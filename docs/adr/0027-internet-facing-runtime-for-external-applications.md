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

- Needs stakeholder sign-off: it changes EGX's network posture.
- A penetration test of the External Runtime is required before go-live.
- Partner Users of External Applications see only their own Partner's records (ADR-0022) and only their own Human Tasks.
- The cross-application Task Inbox on the platform domain is not exposed externally; Partner Users use the Task Inbox inside the External Application's own domain.

## Amendment (2026-12-11)

Partner Users require MFA in every environment; the realm flow enforces it at login and the gateway refuses a session without it. The same MFA rule applies to Admin, Reviewer and Creator per the ADR-0015 amendment. EGX staff may use the internet path only when their role is explicitly allowed on the Application; the default is refuse.
