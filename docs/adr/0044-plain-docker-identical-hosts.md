---
status: accepted
---

# Plain Docker for now: identical hosts behind health-checked load balancing

Production uses plain Docker with Docker Compose, no orchestrator. High availability (ADR-0033) comes from redundancy rather than scheduling:

- Two or more identical application hosts, each running the same Compose stack (API, worker, static Runtime and Studio bundles) with `restart: always`, so crashed containers restart themselves.
- The gateway/load balancer health-checks every host and routes around a failed one within seconds; a dead host is repaired in working hours.
- PostgreSQL runs on its own hosts with Patroni (in Docker) for automatic failover and pgBackRest for backups.
- Deployments go one host at a time: drain, deploy, health-check, continue, giving zero-downtime releases.

## Considered Options

- Docker Swarm mode: same Docker tooling with automatic rescheduling; deferred.
- k3s or an existing EGX container platform: standard self-healing and tooling, more operational work; deferred.

## Consequences

"For now": Swarm or k3s is the upgrade path if host count or operational load grows. Deployment scripts must be idempotent and host-by-host. Elsa's multi-node requirements (distributed lock, clustered Quartz, cache invalidation) apply across the identical hosts.

## Phase 0 P3 result

Verified as the deployment topology this ADR assumes: two identical hosts sharing one PostgreSQL database, started one at a time as a rolling deploy does, one host stopped entirely mid-test and the cluster continuing. The multi-node requirements listed under Consequences (distributed lock, clustered Quartz, cache invalidation) are all satisfied by the shared database alone — no broker or orchestrator is needed at this scale. [ADR-0033 P3 result](0033-single-site-high-availability.md#phase-0-p3-result)

## Research

- [elsa-fit](../research/elsa-fit.md)
- [infra-licensing](../research/infra-licensing.md)
