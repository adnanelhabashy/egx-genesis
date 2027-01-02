// The committed-secret gate of scripts/scan-secrets.sh (issue #193).
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const script = fileURLToPath(new URL("../scan-secrets.sh", import.meta.url));

function git(source, ...args) {
  execFileSync("git", ["-c", "user.name=EGX Tests", "-c", "user.email=tests@example.test",
    "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "-C", source, ...args]);
}

function commit(source) {
  git(source, "add", "--all");
  git(source, "commit", "--quiet", "-m", "Update scanner fixture");
}

function scan(files, removeBeforeScan = false) {
  const source = mkdtempSync(join(tmpdir(), "egx-secret-"));
  try {
    git(source, "init", "--quiet");
    for (const [name, content] of Object.entries(files)) {
      const file = join(source, name);
      mkdirSync(dirname(file), { recursive: true });
      writeFileSync(file, content);
    }
    commit(source);
    if (removeBeforeScan) {
      git(source, "rm", "--quiet", ...Object.keys(files));
      commit(source);
    }
    return spawnSync("bash", [script, "--source", source], { encoding: "utf8" });
  } finally {
    rmSync(source, { recursive: true, force: true });
  }
}

// Assembled at run time so the committed fixture itself is not a secret-like
// literal, while the planted files still hold a realistic high-entropy value.
const fakeKey = ["Zq7v", "N2pL9", "xR4tW8y", "AbCdEfGh"].join("");

test("a committed Telerik licence file fails", () => {
  const result = scan({ "telerik-license.txt": `${fakeKey}\n` });
  assert.equal(result.status, 1);
  assert.match(result.stdout + result.stderr, /telerik-licence-file/);
});

test("a Telerik licence key in configuration fails", () => {
  const result = scan({
    "appsettings.Production.json": `{"Telerik:Reporting:LicenseKey": "${fakeKey}"}`,
  });
  assert.equal(result.status, 1);
  assert.match(result.stdout + result.stderr, /telerik-licence-key/);
});

test("a password-like value fails", () => {
  const result = scan({
    "appsettings.Production.json": `{"Password": "${fakeKey}"}`,
  });
  assert.equal(result.status, 1);
  assert.match(result.stdout + result.stderr, /generic-api-key/);
});

test("the throwaway development realm values pass", () => {
  const result = scan({
    "docker/keycloak/egx-genesis-realm.json": `{
      "secret": "bff-dev-only-secret",
      "credentials": [{ "type": "password", "value": "amira-dev-only" }]
    }`,
  });
  assert.equal(result.status, 0, result.stdout + result.stderr);
});

test("a real secret in a development file still fails", () => {
  const result = scan({
    "docker/keycloak/egx-genesis-realm.json": `{"secret": "${fakeKey}"}`,
  });
  assert.equal(result.status, 1);
});

test("a credential removed in a later commit still fails", () => {
  const result = scan({ "appsettings.json": `{"Password": "${fakeKey}"}` }, true);
  assert.equal(result.status, 1);
  assert.match(result.stdout + result.stderr, /generic-api-key/);
});

test("Env_example_exception_covers_only_empty_settings", () => {
  const settings = (access, secret) => ({
    "deploy/.env.example": `MAYAN_S3_ACCESS_KEY=${access}\nMAYAN_S3_SECRET_KEY=${secret}\n`,
  });
  const empty = scan(settings("", ""));
  assert.equal(empty.status, 0, empty.stdout);
  // Built at run time, so this file holds no credential either.
  const value = ["q7Zk2", "Vx9Lm4", "Tr8Wb3", "Np6Yd"].join("");
  assert.notEqual(scan(settings("", value)).status, 0);
  assert.notEqual(scan(settings(value, "")).status, 0);
});
