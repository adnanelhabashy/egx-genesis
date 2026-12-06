---
status: accepted (Runtime exposure amended by ADR-0027)
---

# Endpoints serve internal and outside parties from the MVP, over private links only

Endpoints are callable from the MVP by both EGX-internal callers and outside parties (member firms, brokers, regulators). Outside parties connect only through EGX's existing leased lines and site-to-site VPNs, never the public internet, so production keeps no public internet exposure and no outbound internet dependency.

Outside traffic reaches only an Endpoint gateway in a separate network segment, which forwards approved calls to the runtime. The design studio, Task Inbox, Elsa, workers and databases are never reachable from partner networks. Every caller is authenticated, by a Personal API Token (ADR-0031) or a Service Identity (ADR-0032); there are no anonymous Endpoints.

## Considered Options

- Internal only in the MVP, outside parties later: rejected by the owner; partner integration is needed from the start.
- Public internet via a DMZ gateway: unnecessary, EGX already has private links to its partners.

## Consequences

Partner-facing Endpoints need their own threat model and penetration test before go-live, partner identities and onboarding in Keycloak, per-partner throttling, and record-level scoping so a partner sees only its own data.
