// Issue #96 (ADR-0019, ADR-0042): the Partner Endpoint gateway serves only /api/runtime/ from
// the partner networks, guards each source IP, and marks its calls; the load balancer strips
// that marker unless it arrives from a configured partner gateway source.
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

const gatewayEnv = {
  EGX_GATEWAY_UPSTREAM: "10.0.0.20:8080",
  EGX_GATEWAY_SOURCES: "10.10.0.0/16,10.20.0.0/16",
  EGX_GATEWAY_CERT: "/etc/egx/partner.crt",
  EGX_GATEWAY_KEY: "/etc/egx/partner.key",
  EGX_GATEWAY_IP_RATE: "30r/s",
  EGX_GATEWAY_IP_BURST: "60",
};

function renderGateway(overrides = {}) {
  return execFileSync("sh", ["deploy/gateway/partner/render.sh"], {
    encoding: "utf8",
    env: { ...process.env, ...gatewayEnv, ...overrides },
  });
}

// deploy/lb/render.sh validates and runs HAProxy. A fake binary on PATH captures the rendered
// configuration and exits, so the test can inspect the real forwarding rules.
function renderLoadBalancer(overrides = {}) {
  const dir = mkdtempSync(join(tmpdir(), "egx-lb-"));
  try {
    const captured = join(dir, "haproxy.cfg");
    const fake = join(dir, "haproxy");
    writeFileSync(fake, `#!/bin/sh
config=""
while [ "$#" -gt 0 ]; do
  if [ "$1" = "-f" ]; then config=$2; shift 2; else shift; fi
done
cp "$config" "$CAPTURED_CONFIG"
`);
    chmodSync(fake, 0o755);
    const result = spawnSync("sh", ["deploy/lb/render.sh"], {
      encoding: "utf8",
      env: {
        ...process.env,
        PATH: `${dir}:${process.env.PATH}`,
        CAPTURED_CONFIG: captured,
        EGX_HOSTS: "h1=10.0.0.11:8080,10.0.0.11:8081",
        EGX_SOCKET: join(dir, "admin.sock"),
        ...overrides,
      },
    });
    assert.equal(result.status, 0, `render.sh failed: ${result.stderr || result.stdout}`);
    return readFileSync(captured, "utf8");
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test("Only_runtime_routes_are_routed", () => {
  const text = renderGateway();
  assert.match(text, /location \/api\/runtime\/ \{/);
  assert.match(text, /location \/ \{[\s\S]*return 404;/);
  assert.doesNotMatch(text, /location \/bff/);
  assert.doesNotMatch(text, /location \/api\/admin/);
  assert.match(text, /proxy_set_header X-Egx-Partner-Gateway 1;/);
  assert.match(text, /limit_req zone=partner_ip burst=60 nodelay;/);
  assert.match(text, /proxy_pass http:\/\/egx_lb;/);
  assert.match(text, /listen 8443 ssl;/);
  assert.match(text, /ssl_protocols TLSv1\.2 TLSv1\.3;/);
});

test("Gateway_partner_sources", () => {
  const text = renderGateway();
  assert.match(text, /allow 10\.10\.0\.0\/16;/);
  assert.match(text, /allow 10\.20\.0\.0\/16;/);
  // Every configured source is allowlisted, then everything else is denied.
  assert.match(text, /allow 10\.20\.0\.0\/16;\s*\n\s*deny all;/);
  assert.equal((text.match(/^\s*allow /gm) ?? []).length, 2);
  assert.doesNotMatch(text, /allow 0\.0\.0\.0\/0;/);
  const injected = spawnSync("sh", ["deploy/gateway/partner/render.sh"], {
    encoding: "utf8",
    env: { ...process.env, ...gatewayEnv, EGX_GATEWAY_SOURCES: "10.10.0.0/16\nallow all" },
  });
  assert.notEqual(injected.status, 0);

  // The load balancer keeps the partner marker only from the configured partner gateway
  // sources; without them it strips the header so an internal caller cannot forge it.
  const trusted = renderLoadBalancer({
    EGX_PARTNER_GATEWAY_SOURCES: "10.10.0.0/16,10.20.0.0/16",
  });
  assert.match(trusted, /acl trusted_partner_gateway src 10\.10\.0\.0\/16 10\.20\.0\.0\/16/);
  assert.match(trusted, /http-request del-header X-Egx-Partner-Gateway unless trusted_partner_gateway/);

  const untrusted = renderLoadBalancer({ EGX_PARTNER_GATEWAY_SOURCES: "" });
  assert.match(untrusted, /http-request del-header X-Egx-Partner-Gateway\n/);
  assert.doesNotMatch(untrusted, /trusted_partner_gateway/);
});
