---
status: accepted
---

# Endpoint callers use Personal API Tokens created after an MFA login; no password grant

A person who will act through Endpoints logs in to the UI with username, password and MFA, then creates a **Personal API Token**: valid for a fixed period (e.g. 90 days), limited to chosen Applications or steps, and revocable at any time. Their organisation's system calls Endpoints with that token. Every action is audited with the person's username, the timestamp and the action. Disabling the person in Keycloak invalidates all their tokens at once.

Logging in through the API with username and password (the OAuth password grant) is not supported: current OAuth security guidance forbids it, it would bypass the MFA required for Partner Users (ADR-0027), it forces other systems to store real passwords, and it exposes a password-guessing target.

## Considered Options

- Username and password exchanged for a token through the API: rejected for the reasons above.
- OAuth authorization code with PKCE from the calling system: safest, but heavy for every Listed Company to implement; may be added later.

## Consequences

Tokens are stored only as hashes, shown once at creation, and listed for the owner and Admin with last-used time. Token creation and revocation are audited.
