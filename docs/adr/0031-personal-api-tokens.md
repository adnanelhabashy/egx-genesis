---
status: accepted
---

# Endpoint callers use Personal API Tokens created after an MFA login; no password grant

A person who will act through Endpoints logs in to the UI with username, password and MFA, then creates a **Personal API Token**: valid for a fixed period (e.g. 90 days), limited to chosen Applications or steps, and revocable at any time. Their organisation's system calls Endpoints with that token. Every action is audited with the person's username, the timestamp and the action. Disabling the person in Keycloak invalidates all their tokens at once.

Logging in through the API with username and password (the OAuth password grant) is not supported: current OAuth security guidance forbids it, it would bypass the MFA required for Partner Users (ADR-0027), it forces other systems to store real passwords, and it exposes a password-guessing target.

## Validation and revocation

Keycloak has no built-in personal access tokens, so EGX Genesis issues them: random opaque tokens stored only as hashes. Every call checks a platform-side user-status cache: is the person still enabled, and do they still hold the required Application Role? A Keycloak event listener pushes disable and role-change events, so revocation normally takes effect within seconds; each cache entry also expires after 5 minutes and is re-checked against Keycloak, bounding the worst case. A short Keycloak outage does not stop Endpoints.

## Considered Options

- Username and password exchanged for a token through the API: rejected for the reasons above.
- Asking Keycloak live on every call: exact, but every call depends on Keycloak availability.
- Checking only at token creation: a dismissed person keeps access until expiry.
- OAuth authorization code with PKCE from the calling system: safest, but heavy for every Listed Company to implement; may be added later.

## Consequences

Tokens are stored only as hashes, shown once at creation, and listed for the owner and Admin with last-used time. Token creation and revocation are audited.

## Phase 0 P8 result

**PASS** ([issue #49](https://github.com/adnanelhabashy/egx-genesis/issues/49)). A disabled user's token is rejected once the cached status expires (bound ≤ 5 minutes), so the revocation blocker did not trigger. Keycloak was simulated; the real event listener is in #88. [Results](../research/dynamic-api-dispatcher.md)

## Research

- [identity-authz](../research/identity-authz.md)
