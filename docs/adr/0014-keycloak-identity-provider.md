---
status: accepted
---

# Keycloak is the identity provider

All EGX Genesis users and service identities authenticate through Keycloak over OIDC. Keycloak is self-hostable and open source, which fits the offline constraint. Cloud identity providers were not chosen. Keycloak federates with EGX's Active Directory (ADR-0016); browsers log in through the .NET BFF (ADR-0025). Needs stakeholder sign-off (architecture spec §11).

Endpoint calls made with Personal API Tokens are authenticated by EGX Genesis, which mirrors user status and roles from Keycloak (ADR-0031).

## Patching

Keycloak patches only its newest minor version, released roughly quarterly. EGX Genesis follows every minor release as a routine: upgrade test first, run an automated login suite (internal users, Partner Users with MFA, Personal API Tokens, Service Identities), then production. Patch releases roll without downtime; minor upgrades take a short planned outage scheduled away from disclosure deadlines (ADR-0033). Red Hat build of Keycloak (commercial long-term support) remains a fallback if routine upgrades prove too costly.

## Research

- [identity-authz](../research/identity-authz.md)
