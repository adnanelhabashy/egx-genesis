---
status: accepted
---

# Tamper-evident audit: append-only, hash-chained, copied outside the platform

Audit records live in their own schema. The runtime database role may only insert into it, never update or delete. Each record carries a hash of the previous one, so any edit or deletion breaks the chain and is detectable by a verification job. Records are also forwarded continuously to a store the Admin does not control (EGX's SIEM or log store if available, otherwise write-once storage), so history survives even a compromised database. The in-platform copy serves fast history screens for auditors and users.

Several accepted decisions rely on this: Admin self-granted data access (ADR-0015), cross-Partner access (ADR-0022) and every Publish.

## Considered Options

- Append-only table without hash chain or external copy: a DBA or stolen superuser could rewrite history unnoticed.
- External store only: no in-platform history screens.

## Consequences

Retention periods are a legal question and need stakeholder sign-off.
