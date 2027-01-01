// T9 Email Approval (ADR-0061): the deployed Runtime bundle serves /sign and its assets, the
// load balancer routes that shell to the Runtime backend, and the gateway's access log maps
// redact both token path forms plus the raw Referer.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import http from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";

const root = fileURLToPath(new URL("../..", import.meta.url));

function renderLoadBalancerFile(overrides = {}) {
  const dir = mkdtempSync(join(tmpdir(), "egx-lb-sign-"));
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
  if (result.status !== 0) {
    rmSync(dir, { recursive: true, force: true });
    throw new Error(`render.sh failed: ${result.stderr || result.stdout}`);
  }
  return {
    dir,
    file: captured,
    text: readFileSync(captured, "utf8"),
    cleanup: () => rmSync(dir, { recursive: true, force: true }),
  };
}

function renderLoadBalancer(overrides = {}) {
  const rendered = renderLoadBalancerFile(overrides);
  try {
    return rendered.text;
  } finally {
    rendered.cleanup();
  }
}

function docker(...args) {
  const result = spawnSync("docker", args, { encoding: "utf8" });
  if (result.status !== 0) throw new Error(`docker ${args.join(" ")}: ${result.stderr || result.stdout}`);
  return result.stdout.trim();
}

function dockerLogs(name) {
  const result = spawnSync("docker", ["logs", name], { encoding: "utf8" });
  return `${result.stdout}\n${result.stderr}`;
}

function containerPort(name, port) {
  const line = docker("port", name, port).split("\n")[0];
  return Number(line.slice(line.lastIndexOf(":") + 1));
}

function request(port, path, headers = {}) {
  return new Promise((resolve, reject) => {
    const outgoing = http.get({ host: "127.0.0.1", port, path, headers }, (response) => {
      response.resume();
      response.on("end", () => resolve(response.statusCode));
    });
    outgoing.on("error", reject);
  });
}

async function waitReady(port, path = "/healthz") {
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    try {
      await request(port, path);
      return;
    } catch {
      await new Promise((resolve) => setTimeout(resolve, 200));
    }
  }
  throw new Error(`container on ${port} did not answer`);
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

test("Load_balancer_suppresses_sign_and_enroll_credential_logs", () => {
  const text = renderLoadBalancer();
  assert.match(text, /acl is_secret_sign path_beg \/sign\/\n/);
  assert.match(text, /acl is_secret_sign_api path_beg \/api\/sign\/\n/);
  assert.match(text, /http-request set-log-level silent if is_secret_sign or is_secret_sign_api/);
});

test("Load_balancer_real_logs_drop_synthetic_sign_and_enroll_markers", async () => {
  const id = String(process.pid);
  const name = `egx-lb-log-${id}`;
  const rendered = renderLoadBalancerFile({
    EGX_HOSTS: "h1=127.0.0.1:9,127.0.0.1:10",
    EGX_SOCKET: "/tmp/egx-haproxy-admin.sock",
  });
  try {
    docker("run", "-d", "--name", name, "-p", "127.0.0.1::8080",
      "-v", `${rendered.file.replace(/\\/g, "/")}:/usr/local/etc/haproxy/haproxy.cfg:ro`,
      "haproxy:3.2-alpine");
    await new Promise((resolve) => setTimeout(resolve, 500));
    let port;
    try {
      port = containerPort(name, "8080/tcp");
    } catch (error) {
      throw new Error(`${error.message}\n${dockerLogs(name)}`);
    }
    await waitReady(port, "/ordinary-probe");
    const shell = `SYNTHETIC-LB-SHELL-${id}`;
    const enroll = `SYNTHETIC-LB-ENROLL-${id}`;
    const api = `SYNTHETIC-LB-API-${id}`;
    const apiEnroll = `SYNTHETIC-LB-API-ENROLL-${id}`;
    const ordinary = `SYNTHETIC-LB-ORDINARY-${id}`;
    await request(port, `/sign/${shell}`);
    await request(port, `/sign/enroll/${enroll}`);
    await request(port, `/api/sign/${api}/verify`);
    await request(port, `/api/sign/enroll/${apiEnroll}/confirm`);
    await request(port, `/ordinary/${ordinary}`);
    await new Promise((resolve) => setTimeout(resolve, 300));
    const written = dockerLogs(name);
    assert.ok(written.includes(ordinary), "ordinary request was not logged, so the check is blind");
    for (const marker of [shell, enroll, api, apiEnroll]) {
      assert.ok(!written.includes(marker), `credential reached the HAProxy log: ${marker}`);
    }
  } finally {
    spawnSync("docker", ["rm", "-f", name], { encoding: "utf8" });
    rendered.cleanup();
  }
});

test("Runtime_bundle_serves_sign_shell_and_its_assets", () => {
  const nginx = readFileSync(join(root, "deploy/nginx/bundle.conf.template"), "utf8");
  assert.match(nginx, /location = \/sign \{[\s\S]*?try_files \/sign\.html =404;/);
  assert.match(nginx, /location ~ \^\/sign\/\[\^\/\]\+\$ \{[\s\S]*?try_files \/sign\.html =404;/);
  assert.match(nginx, /location \/assets\/ \{/);
});

test("Runtime_bundle_redacts_sign_and_enroll_paths_in_access_and_error_logs", async () => {
  const nginx = readFileSync(join(root, "deploy/nginx/bundle.conf.template"), "utf8");
  assert.match(nginx, /map \$request_uri \$egx_bundle_log_uri/);
  assert.match(nginx, /~\^\/sign\/enroll\/\[\^\/\?\]\+\(\?<egx_bundle_enroll_shell>\.\*\)\$ \/sign\/enroll\/\[redacted\]\$egx_bundle_enroll_shell;/);
  assert.match(nginx, /~\^\/sign\/\[\^\/\?\]\+\(\?<egx_bundle_shell>\.\*\)\$ \/sign\/\[redacted\]\$egx_bundle_shell;/);
  assert.match(nginx, /map \$http_referer \$egx_bundle_log_referer/);
  assert.match(nginx, /\/sign\/enroll\/\[redacted\]\$egx_bundle_ref_rest3/);
  assert.match(nginx, /access_log \/dev\/stdout egx_bundle_redacted;/);
  assert.match(nginx, /error_log \/dev\/stderr emerg;/);

  const id = String(process.pid);
  const name = `egx-bundle-log-${id}`;
  try {
    docker("run", "-d", "--rm", "--name", name, "-p", "127.0.0.1::8080",
      "-e", "EGX_BUNDLE_ENTRY=runtime.html",
      "-v", `${join(root, "deploy/nginx/bundle.conf.template").replace(/\\/g, "/")}:/etc/nginx/templates/default.conf.template:ro`,
      "nginx:1.29-alpine");
    // Written inside the container: Docker Desktop ignores file modes on bind mounts.
    docker("exec", name, "sh", "-c", "cd /usr/share/nginx/html && echo sign > sign.html && echo runtime > runtime.html");
    const port = containerPort(name, "8080/tcp");
    await waitReady(port, "/healthz");
    const shell = `SYNTHETIC-BUNDLE-SHELL-${id}`;
    const unreadable = `SYNTHETIC-BUNDLE-UNREADABLE-${id}`;
    const enroll = `SYNTHETIC-BUNDLE-ENROLL-${id}`;
    const apiEnroll = `SYNTHETIC-BUNDLE-API-ENROLL-${id}`;
    const referer = `SYNTHETIC-BUNDLE-REFERER-${id}`;
    await request(port, `/sign/${shell}`);
    await request(port, `/sign/enroll/${enroll}`);
    await request(port, `/api/sign/enroll/${apiEnroll}`, {
      Referer: `https://example.test/sign/${referer}`,
    });
    // A file nginx may not read makes it log the raw request line at crit.
    docker("exec", name, "chmod", "700", "/usr/share/nginx/html");
    await request(port, `/sign/${unreadable}`);
    await new Promise((resolve) => setTimeout(resolve, 250));
    const written = dockerLogs(name);
    assert.ok(written.includes("/sign/[redacted]"), "shell token was not logged as redacted");
    assert.ok(written.includes("/sign/enroll/[redacted]"), "enroll token was not logged as redacted");
    assert.ok(written.includes("/api/sign/enroll/[redacted]"), "API enroll token was not logged as redacted");
    assert.ok(written.includes("https://example.test/sign/[redacted]"), "Referer token was not logged as redacted");
    for (const marker of [shell, unreadable, enroll, apiEnroll, referer]) {
      assert.ok(!written.includes(marker), `credential reached the bundle log: ${marker}`);
    }
  } finally {
    spawnSync("docker", ["rm", "-f", name], { encoding: "utf8" });
  }
});

test("Gateway_log_maps_redact_both_token_forms_and_the_referer", () => {
  const gateway = readFileSync(join(root, "deploy/gateway/nginx.conf.template"), "utf8");
  assert.match(gateway, /~\^\/api\/sign\/\[\^\/\?\]\+\(\?<egx_api_rest>\.\*\)\$ \/api\/sign\/\[redacted\]\$egx_api_rest;/);
  assert.match(gateway, /~\^\/sign\/\[\^\/\?\]\+\(\?<egx_shell_rest>\.\*\)\$ \/sign\/\[redacted\]\$egx_shell_rest;/);
  assert.match(gateway, /~\^\/api\/sign\/enroll\/\[\^\/\?\]\+\(\?<egx_enroll_api_rest>\.\*\)\$ \/api\/sign\/enroll\/\[redacted\]\$egx_enroll_api_rest;/);
  assert.match(gateway, /~\^\/sign\/enroll\/\[\^\/\?\]\+\(\?<egx_enroll_shell_rest>\.\*\)\$ \/sign\/enroll\/\[redacted\]\$egx_enroll_shell_rest;/);
  assert.match(gateway, /map \$http_referer \$egx_log_referer/);
  assert.match(gateway, /\/api\/sign\/\[redacted\]\$egx_ref_rest/);
  assert.match(gateway, /\/sign\/\[redacted\]\$egx_ref_rest2/);
  assert.match(gateway, /\/api\/sign\/enroll\/\[redacted\]\$egx_ref_rest4/);
  assert.match(gateway, /\/sign\/enroll\/\[redacted\]\$egx_ref_rest3/);
  assert.match(gateway, /\$status \$body_bytes_sent "\$egx_log_referer"/);
  assert.match(gateway, /error_log \/dev\/stderr emerg;/);
  assert.doesNotMatch(gateway, /error_log (?!\/dev\/stderr emerg;)/);
});
