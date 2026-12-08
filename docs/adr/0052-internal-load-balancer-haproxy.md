---
status: accepted
---

# Internal load balancer: HAProxy with active health checks and a drain socket

The load balancer in front of the application hosts (ADR-0044) is HAProxy 3.2 (GPL-2.0, verified
in issue #52), configured by `deploy/lb/render.sh` from the host inventory. It health-checks
every host's `/healthz` once a second, takes a host out of rotation after two failed checks and
returns it after two good ones, and answers `X-Egx-Served-By` with the host that served a
request. Its admin socket lets a deploy drain one host and wait for its in-flight requests
before the containers are replaced.

## Considered Options

- NGINX open source (BSD-2-Clause), the gateway choice of ADR-0046: its health checks are
  passive, so a dead host stays in rotation until a request fails, and it cannot drain a host,
  so a host-by-host deploy could not stop new traffic first. Active checks and `health_check`
  are NGINX Plus only.
- Envoy: active health checks and draining, but a far larger component for one internal hop, and
  its Coraza connector is experimental (ADR-0046 research).
- HAProxy Enterprise: paid, excluded (ADR-0050).

## Consequences

- The WAF gateway for the internet-facing Runtime stays NGINX + ModSecurity (ADR-0046). This is
  the internal hop behind it. The load balancer accepts forwarded scheme and client address
  only from configured gateway sources. The API trusts forwarded headers only from addresses configured in
  `Edge__KnownProxies` / `Edge__KnownNetworks`.
- The rollout excludes a target from rotation only while another healthy server is available per
  backend. Runtime and Studio publish their content-hashed assets to separate directories on shared
  storage before serving HTML, so requests for assets work across hosts running different versions.
- A request is retried on another host only when the connection never opened
  (`retry-on conn-failure`), so nothing has been sent and no write can be replayed.
- The admin socket is reachable only inside the load balancer container; the deploy scripts
  reach it with `docker exec`. Anyone who can write to it can take hosts out of service.
- Adding a host is one entry in `EGX_HOSTS`: the configuration is rendered, never edited, so no
  hostnames or addresses live in the repository (ADR-0039).

## Research

- [infra-licensing](../research/infra-licensing.md)
- [dependency-licence-audit](../research/dependency-licence-audit.md)
