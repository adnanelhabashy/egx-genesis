# PostgreSQL primary failover (Patroni)

Automatic failover of the platform database (ADR-0033, ADR-0044, issue #227). The database
stack (`deploy/postgres/compose.yml`, profile `patroni`) runs three nodes (`pg-1`, `pg-2`,
`pg-3`) with etcd on the same hosts. Patroni keeps exactly one synchronous replica
(`synchronous_mode: true`, `synchronous_node_count: 1`) so a committed transaction is never lost
when the primary dies.

| What | Where |
|---|---|
| Cluster config | `deploy/postgres/patroni.yml`, rendered per node by `deploy/postgres/patroni-entrypoint.sh` |
| Client connections | `pg_hba`: application subnet `10.0.0.0/24` only; replication from `10.0.1.0/24` |
| etcd and Patroni API | etcd listens only on the database network and loopback; Patroni's unsafe REST endpoints (switchover, restart, reload) accept only `10.0.1.0/24`. `failover.sh --check` proves both from the app network |
| etcd supervision | If a node's etcd exits, the entrypoint stops Patroni and the container restarts; `--check` kills a replica's etcd and waits for it to come back healthy |
| App connection strings | `Host=pg-1,pg-2,pg-3;...;Target Session Attributes=read-write` in `deploy/.env.example` |
| Drill | `scripts/drills/failover.sh`, nightly job `failover` in `.github/workflows/nightly-drills.yml` |

## How reconnection works

Every module connection string lists all three database hosts with `Target Session
Attributes=read-write`. Npgsql probes the hosts and opens connections only to the current
Patroni leader. When the leader is killed, Patroni promotes the synchronous replica (usually
within `ttl`, 30 seconds); in-flight requests on the dead connection fail rather than replaying
non-idempotent writes, and the next request from either application host opens a connection to
the promoted replica without restarting the host. `workflows.resume_outbox` is written in the
same transaction as the task completion, so a completion is never queued twice.

## Drills

Build the database image once (`docker build -t egx/egx-genesis-postgres:local -f
deploy/images/postgres.Dockerfile .`), then:

```bash
scripts/drills/failover.sh --check   # three-node cluster healthy + pgBackRest check; prints patroni=ready
scripts/drills/failover.sh           # full two-host TLS + Keycloak login drill; prints completions=1 retries=0
```

The full drill boots the two-host stack (`deploy/compose.yml`) behind an HAProxy TLS terminator,
logs in through Keycloak's HTML form, seeds one Human Task, completes it concurrently from both
hosts while killing the leader, and verifies exactly one completion, one `resume_outbox` row and
one `human_task_events` row on the promoted primary. It uses throwaway credentials and removes
its own containers and volumes on exit.

## If promotion stalls

1. Check `docker exec <pg-container> patronictl -c /tmp/patroni.yml list`: a replica needs the
   synchronous standby state before it can be promoted without data loss.
2. Check etcd quorum on the remaining nodes (`etcdctl endpoint health`): two of three database
   hosts must be up for the DCS to elect a leader.
3. Check that the promoted node accepts writes (`select not pg_is_in_recovery()`) and that
   `archive-push` is healthy (`docs/runbooks/restore.md`); with `synchronous_commit=on` and no
   reachable synchronous standby, writes block until one returns or Patroni fails over.
