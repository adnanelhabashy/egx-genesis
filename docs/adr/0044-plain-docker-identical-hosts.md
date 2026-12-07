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

P3 verified Elsa coordination across two identical worker processes sharing PostgreSQL. Each process has its own Quartz scheduler and definition cache. The timer test kills one process and observes the survivor, and the restart test replaces both processes. The tested scenarios needed no broker or orchestrator. The spike ran both workers on one machine. Production deployment and physical host failover are covered separately in ADR-0033. [ADR-0033 P3 result](0033-single-site-high-availability.md#phase-0-p3-result)

## Research

- [elsa-fit](../research/elsa-fit.md)
- [infra-licensing](../research/infra-licensing.md)
