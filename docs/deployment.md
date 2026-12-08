# Deployment

Two or more identical application hosts behind one health-checked load balancer (ADR-0033,
ADR-0044), deployed one host at a time by plain, idempotent scripts.

| Component | Runs on | What it is |
|---|---|---|
| `deploy/compose.yml` | every application host | API + BFF, worker, Runtime bundle, Studio bundle (dev and test only) |
| `deploy/lb/compose.yml` | the load balancer host | HAProxy, configured by `deploy/lb/render.sh` (ADR-0052) |
| `scripts/deploy.sh` | CI or an operator | host-by-host rollout; calls `deploy/deploy-host.sh` per host |
| `scripts/two-host-smoke.sh` | CI and developers | proves failover, host-by-host deploy and idempotency on one engine |

## Routing

The load balancer keeps one server per host and decides by path:

| Request | Backend |
|---|---|
| `/bff/…`, `/api/…`, `/healthz`, the OIDC callbacks, everything else | the host's API |
| `/runtime/…` | the host's Runtime bundle |
| `/studio/…` | the host's Studio bundle, only when `EGX_STUDIO_ENABLED=true` |
| `/internal/…` | blocked at the load balancer. Peer hosts call each other's private API addresses directly |

Every backend health-checks `/healthz` on each host once a second: two failed checks take a host
out of rotation, two good checks bring it back, and a request whose connection never opened is
retried on another host. A request already in flight to a host that dies can still fail: its
outcome is uncertain, so it is not replayed (ADR-0040). Each answer carries `X-Egx-Served-By`
with the host that served it.

## Configuring a host

`deploy/.env.example` lists every key. On a host the file is `deploy/.env`, filled from the
deployment's secret provider and never committed (ADR-0039).

| Key | Purpose |
|---|---|
| `PLATFORM_DOMAIN`, `ASPNETCORE_ENVIRONMENT` | the platform domain Applications are subdomains of (ADR-0020) |
| `ACCESS_CONNECTION_STRING`, `APPLICATIONS_CONNECTION_STRING`, `AUDIT_CONNECTION_STRING`, `RECORDS_CONNECTION_STRING` | the corresponding module runtime roles (ADR-0005) |
| `WORKFLOWS_CONNECTION_STRING` | the Workflows runtime role on the shared PostgreSQL database, using the same database on every host |
| `PLATFORM_HOSTS`, `PLATFORM_INTERNAL_TOKEN` | the private API addresses for Release refresh and the shared internal credential (ADR-0045) |
| `AUTH_AUTHORITY`, `AUTH_CLIENT_ID`, `AUTH_CLIENT_SECRET` | the Keycloak realm and the BFF's confidential client (ADR-0014) |
| `AUTH_KEYRING_DIR`, `AUTH_KEYRING_CERTIFICATE_PASSWORD` | Data Protection key ring shared by every host, holding `egx-keyring.pfx`. The directory must be writable and the certificate readable by the API's uid 1654 |
| `EGX_ASSETS_DIR` | shared filesystem directory mounted on every host, separate from the key ring. Bundle containers publish content-hashed assets here before serving HTML. Keep assets for HTML still in use, including rollback versions. Studio and Runtime use separate directories |
| `EDGE_KNOWN_PROXIES`, `EDGE_KNOWN_NETWORKS` | the load balancer, the only source of trusted `X-Forwarded-*` headers. Empty means every forwarded header is ignored |
| `EGX_REGISTRY`, `EGX_IMAGE_TAG` | where the images come from; unset uses local images |
| `EGX_BIND_ADDRESS`, `API_PORT`, `RUNTIME_PORT`, `STUDIO_PORT` | the private host address and ports reachable by the load balancer. Ports default to 8080, 8081 and 8082. The default bind is loopback; for multiple hosts use a private interface. Allow the load balancer and private peer hosts to reach the API port. Restrict the bundle ports to the load balancer |

TLS is terminated by the gateway in front of the load balancer (ADR-0046, issue #110), so run the
stack behind that gateway. Set `EGX_GATEWAY_SOURCES` on the load balancer to the gateway's
source addresses or CIDRs as seen by HAProxy, separated by spaces. The gateway preserves the
browser's `Host` and replaces both forwarded headers with the client scheme and client address.
HAProxy only passes those headers from configured gateways. Set `EGX_LB_BIND_ADDRESS` to the
private interface if the gateway is remote, and limit ingress to the gateway.
`EGX_LB_IMAGE` accepts a digest-pinned reference to the internal HAProxy mirror.

To deploy Studio in a test environment, set `ASPNETCORE_ENVIRONMENT=Test` and
`COMPOSE_PROFILES=studio` on each host, and enable `EGX_STUDIO_ENABLED=true` with a Studio address
for every host in the load balancer inventory. The Studio image accepts only `Development` or
`Test`.

### Preparing the Workflow database

Before starting workers with a new schema version, run the migration command once with the
database migration role. Provide `Workflows__ConnectionString` through the secret provider in
the migration process environment. The migration role needs to own the Elsa and Quartz schema
objects and be able to create them on the first deployment. The pinned Quartz provider creates
its EF migration history in the connection's default schema (`public` by default).

```bash
dotnet EgxGenesis.Worker.dll migrate-workflows
```

Grant the configured Workflows runtime role access to the migrated objects. For the standard
`egx_workflows` role, run these grants as the migration role after each migration.

```sql
GRANT USAGE ON SCHEMA "Elsa", quartz TO egx_workflows;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "Elsa", quartz TO egx_workflows;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA "Elsa", quartz TO egx_workflows;
```

Both workers use PostgreSQL advisory locks and share the Quartz cluster. Set `PLATFORM_HOSTS`
to every peer API's private address before starting each production host. Each API forwards
Release refresh to its own worker over the private Compose network and waits for confirmation.
The worker also checks the active Releases in PostgreSQL every 30 seconds.

## Deploying

```bash
EGX_HOSTS="h1=10.0.0.11:8080,10.0.0.11:8081 h2=10.0.0.12:8080,10.0.0.12:8081" \
EGX_LB_ADDRESS=10.0.0.5 scripts/deploy.sh
```

`EGX_HOSTS` lists each host with the addresses the load balancer reaches its API and Runtime
ports on. A remote checkout and its environment file must already be present on each host.
Use the same release tag on all hosts and run one rollout at a time. The rollout handles
unavailable hosts first so a retry can restore redundancy before touching a serving peer.
For every host in turn, `deploy/deploy-host.sh`:

1. **drains** it — confirms every affected backend has another healthy server, puts the
   target in maintenance, and waits for active sessions to finish;
2. **deploys** — pulls the configured images over SSH, then runs `docker compose up -d --wait`,
   which leaves an unchanged stack untouched;
3. **health-checks** — checks the API, worker and every enabled bundle for health;
4. **returns it to service** — sets the servers ready and waits until the load balancer's own
   checks pass.

A failure stops the rollout and the script keeps the target out of rotation. A drain timeout stops
before replacing containers. An unchanged host is drained and returned without a container being
replaced. The remaining environment (`EGX_SSH_USER`, `EGX_DIR`, `EGX_ENV_FILE`,
`EGX_LB_CONTAINER`, the timeouts) is documented at the top of `deploy/deploy-host.sh`.

## Proving it

```bash
scripts/two-host-smoke.sh
```

Builds the images and starts two isolated Compose projects and the load balancer on one
Docker engine. The proof exercises failover, recovery with one surviving host, both bundles,
asset availability across mixed Runtime versions, and a second deploy that replaces no
containers. CI runs it on every push to main and every pull request.

## Not here yet

- The TLS gateway with ModSecurity and the OWASP Core Rule Set (ADR-0046, issue #110).
- The static bundles supply entry pages and a link to the BFF sign-in. Studio builders and
  Runtime screens land through their own issues (#69, #101–#105 and the platform roadmap).
- PostgreSQL high availability and backups (issue #109), the Outage Notice runbook (issue #111).
- Production deploys run from EGX GitLab CI on EGX runners once the repository moves
  (ADR-0039, issue #112). GitHub CI exercises the scripts on a local engine. The SSH transport
  and infrastructure mounts still need an EGX deployment test.
