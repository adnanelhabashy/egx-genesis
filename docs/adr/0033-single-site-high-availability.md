---
status: accepted
---

# High availability within one data centre, with an Outage Notice procedure

Production runs highly available within one data centre: at least two identical application hosts, each running the API and a worker (ADR-0044), PostgreSQL primary plus standby with automatic failover (e.g. Patroni), replicated object storage, and backups copied to a second location. A single server, disk or process failure costs seconds to minutes. Loss of the whole data centre is recovered from backup within the spec's targets (RPO 15 minutes, RTO 4 hours, availability 99.9% monthly).

Because Listed Companies have legal disclosure deadlines, an Admin can record an audited **Outage Notice** when EGX Genesis is unavailable; deadlines that fall inside the notice are formally extended. This turns "EGX caused a missed deadline" into a defined procedure. Needs stakeholder sign-off.

## Considered Options

- Two data centres, active-passive: about 1-hour recovery from site loss, but far higher infrastructure and operations cost.
- Single server plus backups: every hardware fault becomes a multi-hour outage near deadlines.

## Consequences

Elsa workers on multiple nodes need the distributed locking Elsa requires (verified in Phase 0 test P3). Failover, restore and Outage Notice procedures need written runbooks and periodic drills.

## Research

- [elsa-fit](../research/elsa-fit.md)
