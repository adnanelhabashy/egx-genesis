---
status: accepted
---

# Authorization is our own layer in Access, enforced by Records on every path

Creators define permissions per Application Role as Definitions, reviewed and published with the Release: allowed actions, Entities, and which fields are readable or writable. The `Access` module evaluates them; `Records` (the only path to Business Records, ADR-0001) applies them on every path: unreadable fields are stripped from Form, Grid, Endpoint and export responses, and writes to unwritable fields are rejected. Record-level filters (Application, Partner Owner) compile to SQL conditions combined with row-level security (ADR-0005, ADR-0022). Deny by default.

Example: a Disclosure's `examinerNotes` field readable and writable by EGX Examiners and unreadable by Partner Users cannot leak through any path, because every path goes through `Records`.

## Considered Options

- External policy engines: OpenFGA list queries stop at 1,000 results by default; OPA adds a Go service and a new policy language; Casbin cannot filter lists; Cedar has no .NET binding.

## Research

- [identity-authz](../research/identity-authz.md)
