// Issue #76 (ADR-0027): the internet gateway serves only the External Application Runtime.
// The test renders the real gateway through deploy/gateway/compose.yml, with a throwaway TLS
// certificate and two local upstreams standing in for the load balancer and Keycloak, then
// asks it from outside: the allowlisted Runtime paths reach the upstream, everything else is
// 404, and OWASP CRS blocks an injection.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import http from "node:http";
import https from "node:https";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, before, test } from "node:test";
import { fileURLToPath } from "node:url";

const composeFile = fileURLToPath(new URL("../../deploy/gateway/compose.yml", import.meta.url));
const externalHost = "hr.egx.test";
const platformHost = "egx.test";
const keycloakHost = "kc.egx.test";

const id = String(process.pid);
const project = `egx-gateway-${id}`;
const tlsDir = mkdtempSync(join(tmpdir(), "egx-gateway-tls-"));
const state = { port: 0, api: null, keycloak: null, apiHits: [], keycloakHits: [], env: {} };

// The gateway reaches these through host.docker.internal, which on a Linux engine is the
// bridge address rather than loopback, so the throwaway upstreams listen on every interface.
function listen(server) {
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "0.0.0.0", () => resolve(server.address().port));
  });
}

function compose(...args) {
  const result = spawnSync("docker", ["compose", "-f", composeFile, "-p", project, ...args], {
    encoding: "utf8",
    env: { ...process.env, ...state.env },
  });
  if (result.status !== 0) throw new Error(`docker compose ${args.join(" ")}: ${result.stderr || result.stdout}`);
  return result.stdout;
}

function certificate() {
  const result = spawnSync("openssl", [
    "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
    "-keyout", join(tlsDir, "tls.key"), "-out", join(tlsDir, "tls.crt"),
    "-subj", `/CN=${externalHost}`,
    "-addext", `subjectAltName=DNS:${externalHost},DNS:${keycloakHost}`,
  ], { encoding: "utf8" });
  if (result.status !== 0) throw new Error(`openssl: ${result.stderr || result.stdout}`);
}

// One request as an outside client: TLS with the test certificate, Host and SNI naming the
// public host the gateway must route on.
function request(path, host, headers = {}, method = "GET") {
  return new Promise((resolve, reject) => {
    const outgoing = https.request({
      host: "127.0.0.1",
      port: state.port,
      path,
      method,
      servername: host,
      headers: { Host: host, ...headers },
      rejectUnauthorized: false,
    }, (response) => {
      let body = "";
      response.on("data", (chunk) => { body += chunk; });
      response.on("end", () => resolve({ status: response.statusCode, body }));
    });
    outgoing.on("error", reject);
    outgoing.end();
  });
}

const readiness = (path, host) => new Promise((resolve) => {
  const probe = https.request({
    host: "127.0.0.1", port: state.port, path, servername: host,
    headers: { Host: host }, rejectUnauthorized: false, timeout: 1000,
  }, (response) => { response.resume(); resolve(true); });
  probe.on("error", () => resolve(false));
  probe.on("timeout", () => { probe.destroy(); resolve(false); });
  probe.end();
});

before(async () => {
  certificate();
  state.api = http.createServer((req, res) => {
    state.apiHits.push({ url: req.url, edge: req.headers["x-egx-edge"], host: req.headers.host });
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ upstream: "api", url: req.url }));
  });
  state.keycloak = http.createServer((req, res) => {
    state.keycloakHits.push({ url: req.url });
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ upstream: "keycloak", url: req.url }));
  });
  const apiPort = await listen(state.api);
  const keycloakPort = await listen(state.keycloak);

  const free = http.createServer();
  state.port = await listen(free);
  await new Promise((resolve) => free.close(resolve));

  state.env = {
    EGX_GATEWAY_TLS_DIR: tlsDir,
    EGX_GATEWAY_HTTPS_PORT: String(state.port),
    EGX_GATEWAY_CONTAINER: `egx-gateway-${id}`,
    EGX_EXTERNAL_HOSTS: externalHost,
    EGX_GATEWAY_UPSTREAM: `host.docker.internal:${apiPort}`,
    EGX_KEYCLOAK_URL: `https://${keycloakHost}`,
    EGX_KEYCLOAK_UPSTREAM: `host.docker.internal:${keycloakPort}`,
  };
  compose("up", "-d");

  const deadline = Date.now() + 60_000;
  while (Date.now() < deadline) {
    if (await readiness("/healthz", externalHost)) return;
    await new Promise((resolve) => setTimeout(resolve, 500));
  }
  const logs = spawnSync("docker", ["logs", `egx-gateway-${id}`], { encoding: "utf8" });
  throw new Error(`gateway did not become ready:\n${logs.stdout}\n${logs.stderr}`);
}, { timeout: 240_000 });

after(async () => {
  try {
    if (state.env.EGX_EXTERNAL_HOSTS) compose("down", "--remove-orphans");
  } finally {
    state.api?.close();
    state.keycloak?.close();
    rmSync(tlsDir, { recursive: true, force: true });
  }
});

test("Gateway_allowlist", async () => {
  for (const path of ["/studio", "/elsa", "/api/admin/applications", "/internal/refresh"]) {
    assert.equal((await request(path, externalHost)).status, 404, path);
  }

  // No server block for the platform domain: the cross-Application Task Inbox is not routed,
  // and neither is the Admin Task Inbox on an External Application host.
  for (const path of ["/tasks", "/api/tasks", "/api/admin/tasks"]) {
    assert.equal((await request(path, platformHost)).status, 404, path);
  }
  assert.equal((await request("/api/admin/tasks", externalHost)).status, 404, "/api/admin/tasks");
});

test("Email_approval_confirm_page_is_the_only_public_route", async () => {
  state.apiHits.length = 0;
  const shellMarker = `SYNTHETIC-SHELL-${id}`;
  const apiMarker = `SYNTHETIC-API-${id}`;
  const refererMarker = `SYNTHETIC-REFERER-${id}`;
  const enrollShellMarker = `SYNTHETIC-ENROLL-SHELL-${id}`;
  const enrollApiMarker = `SYNTHETIC-ENROLL-API-${id}`;
  const enrollRefererMarker = `SYNTHETIC-ENROLL-REFERER-${id}`;
  const referer = `https://${externalHost}/api/sign/${refererMarker}/verify`;
  const enrollReferer = `https://${externalHost}/sign/enroll/${enrollRefererMarker}`;
  // T9/ADR-0061: the confirm shell and its narrow API reach the API on the External host;
  // the platform domain stays unrouted and both token path forms and the Referer are redacted.
  for (const path of ["/sign", `/sign/${shellMarker}`, `/api/sign/${apiMarker}/verify`, "/api/sign/session"]) {
    assert.equal((await request(path, externalHost, { Referer: referer })).status, 200, path);
  }
  for (const path of [`/sign/enroll/${enrollShellMarker}`, `/api/sign/enroll/${enrollApiMarker}/confirm`]) {
    assert.equal((await request(path, externalHost, { Referer: enrollReferer })).status, 200, path);
  }
  assert.equal((await request(`/sign/${shellMarker}`, platformHost)).status, 404, "platform /sign");
  // The API still never sees the token as a sign-in: only the dedicated /sign routes are added.
  assert.equal((await request("/api/recordings", externalHost)).status, 404, "/api/recordings");
  await new Promise((resolve) => setTimeout(resolve, 250));
  const logs = spawnSync("docker", ["logs", `egx-gateway-${id}`], { encoding: "utf8" });
  const written = `${logs.stdout}\n${logs.stderr}`;
  assert.ok(written.includes("/sign/[redacted]"), "access log did not redact the shell token");
  assert.ok(written.includes("/api/sign/[redacted]/verify"), "access log did not redact the API token");
  assert.ok(written.includes("/sign/enroll/[redacted]"), "access log did not redact the enroll shell token");
  assert.ok(written.includes("/api/sign/enroll/[redacted]/confirm"), "access log did not redact the enroll API token");
  assert.ok(!written.includes(shellMarker), "shell token reached the gateway log");
  assert.ok(!written.includes(apiMarker), "API token reached the gateway log");
  assert.ok(!written.includes(refererMarker), "Referer token reached the gateway log");
  assert.ok(!written.includes(enrollShellMarker), "enroll shell token reached the gateway log");
  assert.ok(!written.includes(enrollApiMarker), "enroll API token reached the gateway log");
  assert.ok(!written.includes(enrollRefererMarker), "enroll Referer token reached the gateway log");
});

test("Internet_gateway_refuses_endpoints", async () => {
  state.apiHits.length = 0;

  // A Runtime API path reaches the API, marked as gateway traffic so the host can gate on it.
  const allowed = await request("/api/records/hr/Disclosure", externalHost,
    { "X-Egx-Edge": "forged" });
  assert.equal(allowed.status, 200);
  assert.deepEqual(state.apiHits.map((hit) => hit.url), ["/api/records/hr/Disclosure"]);
  assert.equal(state.apiHits[0].edge, "gateway", "the gateway, not the caller, sets X-Egx-Edge");
  assert.equal(state.apiHits[0].host, externalHost);

  // The endpoints an external caller must not reach never leave the gateway.
  for (const path of ["/api/admin/applications", "/api/design/applications/hr/publish", "/internal/refresh"]) {
    assert.equal((await request(path, externalHost)).status, 404, path);
  }
  assert.equal(state.apiHits.length, 1, "a refused path reached the API");
});

test("Keycloak_admin_not_exposed", async () => {
  state.keycloakHits.length = 0;

  const discovery = await request("/realms/egx-genesis/.well-known/openid-configuration", keycloakHost);
  assert.equal(discovery.status, 200);
  assert.deepEqual(state.keycloakHits.map((hit) => hit.url),
    ["/realms/egx-genesis/.well-known/openid-configuration"]);

  for (const path of ["/admin/master/console/", "/realms/master/.well-known/openid-configuration"]) {
    assert.equal((await request(path, keycloakHost)).status, 404, path);
  }
  assert.equal(state.keycloakHits.length, 1, "a refused path reached Keycloak");
});

test("Gateway_waf_blocks_injection", async () => {
  const blocked = await request(`/?q=${encodeURIComponent("<script>alert(1)</script>")}`, externalHost);
  assert.equal(blocked.status, 403, "OWASP CRS did not block a cross-site scripting payload");
});
