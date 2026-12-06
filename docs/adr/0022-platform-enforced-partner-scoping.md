---
status: accepted
---

# Partner data scoping is enforced by the platform, not configured per Endpoint

Each Partner has a Keycloak identity carrying its Partner id. An Entity holding Partner-owned data has a Partner Owner field. On every read and write by a Partner User or a Partner's system (UI, Grid, export or Endpoint), `Records` automatically restricts reads to records the caller owns and rejects writes outside it; Creators cannot disable this. A record owned by another Partner is answered as `404 Not Found`, never `403`, so its existence is not revealed. Access across Partners (e.g. a regulator) requires an explicit, audited Application Role.

## Considered Options

- Creators configure a filter on each Endpoint: one forgotten filter leaks one broker's data to another, the worst failure an exchange API can have.
