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
| `ACCESS_CONNECTION_STRING` | the runtime database role, never the migration role (ADR-0005) |
| `AUTH_AUTHORITY`, `AUTH_CLIENT_ID`, `AUTH_CLIENT_SECRET` | the Keycloak realm and the BFF's confidential client (ADR-0014) |
| `AUTH_KEYRING_DIR`, `AUTH_KEYRING_CERTIFICATE_PASSWORD` | Data Protection key ring shared by every host, holding `egx-keyring.pfx`. Required for more than one host: without it a session started on one host cannot be read on the other. The directory must be writable and the certificate readable by the API's uid 1654 — OpenSSL 3 writes a PKCS#12 as `0600`, which the container cannot read |
| `EDGE_KNOWN_PROXIES`, `EDGE_KNOWN_NETWORKS` | the load balancer, the only source of trusted `X-Forwarded-*` headers. Empty means every forwarded header is ignored |
| `EGX_REGISTRY`, `EGX_IMAGE_TAG` | where the images come from; unset uses local images |
| `API_PORT`, `RUNTIME_PORT`, `STUDIO_PORT` | the host ports the load balancer reaches (8080, 8081, 8082) |

TLS is terminated by the gateway in front of the load balancer (ADR-0046, issue #110), so run the
stack behind that gateway: the session cookie is `Secure` and the BFF needs the browser's scheme.

## Deploying

```bash
EGX_HOSTS="h1=10.0.0.11:8080,10.0.0.11:8081 h2=10.0.0.12:8080,10.0.0.12:8081" \
EGX_LB_ADDRESS=10.0.0.5 scripts/deploy.sh
```

`EGX_HOSTS` lists each host with the addresses the load balancer reaches its API and Runtime
ports on. For every host in turn, `deploy/deploy-host.sh`:

1. **drains** it — sets every one of its load balancer servers to `drain` and waits until no
   session is left, so nothing is in flight;
2. **deploys** — pulls the images when `EGX_REGISTRY` is set, then `docker compose up -d --wait`,
   which leaves an unchanged stack untouched;
3. **health-checks** — waits until the API and every bundle report healthy;
4. **returns it to service** — sets the servers ready and waits until the load balancer's own
   checks pass.

A host that fails stays out of service and the rollout stops there; earlier hosts are already on
the new version. Re-running the script is safe: an unchanged host is drained and returned without
a container being replaced. The remaining environment (`EGX_SSH_USER`, `EGX_DIR`, `EGX_ENV_FILE`,
`EGX_LB_CONTAINER`, the timeouts) is documented at the top of `deploy/deploy-host.sh`.

## Proving it

```bash
scripts/two-host-smoke.sh
```

Builds the images, starts two hosts and the load balancer on one Docker engine, then asserts that
both hosts serve traffic, that killing one is routed around without a failed request, that
`scripts/deploy.sh` drains and returns each host in turn without a failed request, and that a
second deploy replaces nothing. CI runs it on every push and pull request.

## Not here yet

- The TLS gateway with ModSecurity and the OWASP Core Rule Set (ADR-0046, issue #110).
- The Studio bundle itself: `deploy/compose.yml` defines the service behind the `studio` profile,
  and its entry document lands with the Studio builders (#69, #101–#105). Until then the profile
  stays off and the image build fails rather than serving a stand-in.
- PostgreSQL high availability and backups (issue #109), the Outage Notice runbook (issue #111).
- Production deploys run from EGX GitLab CI on EGX runners once the repository moves
  (ADR-0039). GitHub CI proves the scripts; it never deploys to production.
