// The committed-secret gate of scripts/scan-secrets.sh (issue #193).
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const script = fileURLToPath(new URL("../scan-secrets.sh", import.meta.url));

function scan(files) {
  const source = mkdtempSync(join(tmpdir(), "egx-secret-"));
  for (const [name, content] of Object.entries(files)) {
    const file = join(source, name);
    mkdirSync(dirname(file), { recursive: true });
    writeFileSync(file, content);
  }
  return spawnSync(script, ["--source", source], { encoding: "utf8" });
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
      "secret": "dev-only-${fakeKey}",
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
