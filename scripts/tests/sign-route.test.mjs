// T9 Email Approval (ADR-0061): the deployed Runtime bundle serves /sign and its assets, the
// load balancer routes that shell to the Runtime backend, and the gateway's access log maps
// redact both token path forms plus the raw Referer.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const root = fileURLToPath(new URL("../..", import.meta.url));

function renderLoadBalancer(overrides = {}) {
  const dir = mkdtempSync(join(tmpdir(), "egx-lb-sign-"));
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
      cwd: root,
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

test("Load_balancer_routes_sign_shell_to_runtime_bundle", () => {
  const text = renderLoadBalancer();
  assert.match(text, /acl is_sign path \/sign\n/);
  assert.match(text, /acl is_sign path_beg \/sign\/\n/);
  assert.match(text, /use_backend runtime if is_sign/);
  // The Runtime backend strips only its own /runtime/ prefix, so /sign reaches the bundle intact.
  assert.match(text, /http-request replace-path \^\/runtime\/\?\(\.\*\) \/\\1/);
  assert.doesNotMatch(text, /http-request replace-path \^\/sign/);
});

test("Runtime_bundle_serves_sign_shell_and_its_assets", () => {
  const nginx = readFileSync(join(root, "deploy/nginx/bundle.conf.template"), "utf8");
  assert.match(nginx, /location = \/sign \{[\s\S]*?try_files \/sign\.html =404;/);
  assert.match(nginx, /location ~ \^\/sign\/\[\^\/\]\+\$ \{[\s\S]*?try_files \/sign\.html =404;/);
  assert.match(nginx, /location \/assets\/ \{/);
});

test("Gateway_log_maps_redact_both_token_forms_and_the_referer", () => {
  const gateway = readFileSync(join(root, "deploy/gateway/nginx.conf.template"), "utf8");
  assert.match(gateway, /~\^\/api\/sign\/\[\^\/\?\]\+\(\?<egx_api_rest>\.\*\)\$ \/api\/sign\/\[redacted\]\$egx_api_rest;/);
  assert.match(gateway, /~\^\/sign\/\[\^\/\?\]\+\(\?<egx_shell_rest>\.\*\)\$ \/sign\/\[redacted\]\$egx_shell_rest;/);
  assert.match(gateway, /map \$http_referer \$egx_log_referer/);
  assert.match(gateway, /\/api\/sign\/\[redacted\]\$egx_ref_rest/);
  assert.match(gateway, /\/sign\/\[redacted\]\$egx_ref_rest2/);
  assert.match(gateway, /\$status \$body_bytes_sent "\$egx_log_referer"/);
});
