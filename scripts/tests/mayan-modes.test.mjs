// MAYAN_MODE chooses where Mayan runs (ADR-0059): with Genesis, elsewhere, or not at all.
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, test } from "node:test";
import { fileURLToPath } from "node:url";

const repo = fileURLToPath(new URL("../../", import.meta.url));
const required = (path) => [...readFileSync(join(repo, path), "utf8").matchAll(/\$\{([A-Z0-9_]+):\?/g)].map((match) => match[1]);
const genesis = required("deploy/compose.yml");
const mayan = required("deploy/mayan/compose.yml").filter((name) => !genesis.includes(name));
const work = mkdtempSync(join(tmpdir(), "mayan-modes-"));
after(() => rmSync(work, { recursive: true }));

function config(names, settings = {}, files = ["deploy/compose.yml"]) {
  const envFile = join(work, "host.env");
  const values = { ...Object.fromEntries(names.map((name) => [name, `test-${name}`])), ...settings };
  writeFileSync(envFile, Object.entries(values).map(([name, value]) => `${name}=${value}\n`).join(""));
  const result = spawnSync("docker",
    ["compose", "--env-file", envFile, ...files.flatMap((file) => ["-f", file]), "config", "--format", "json"],
    { cwd: repo, encoding: "utf8", env: { PATH: process.env.PATH, HOME: process.env.HOME } });
  return { ...result, stack: result.status === 0 ? JSON.parse(result.stdout) : undefined };
}
const mayanServices = (stack) => Object.keys(stack.services).filter((name) => name.startsWith("mayan"));

test("Mayan_is_included_by_default", () => {
  const { stack, stderr } = config([...genesis, ...mayan]);
  assert.ok(stack, stderr);
  assert.ok(mayanServices(stack).includes("mayan"));
  for (const name of ["api", "worker"]) {
    assert.equal(stack.services[name].environment.Mayan__BaseUrl, "http://mayan:8000");
    const token = stack.services[name].environment.Mayan__TokenFile;
    assert.ok(stack.services[name].volumes.some((volume) => volume.source === "mayan-token" && token.startsWith(volume.target)));
  }
  assert.ok(!stack.services.mayan.ports, "an included Mayan is not published");
});

test("External_needs_only_the_address_and_token", () => {
  const settings = { MAYAN_MODE: "external", MAYAN_BASE_URL: "https://documents.example", MAYAN_TOKEN: "secret" };
  const { stack, stderr } = config(genesis, settings);
  assert.ok(stack, stderr);
  assert.deepEqual(mayanServices(stack), []);
  for (const name of ["api", "worker"]) {
    assert.equal(stack.services[name].environment.Mayan__BaseUrl, "https://documents.example");
    assert.equal(stack.services[name].environment.Mayan__Token, "secret");
  }
  for (const missing of ["MAYAN_BASE_URL", "MAYAN_TOKEN"]) {
    const refused = config(genesis, { ...settings, [missing]: "" });
    assert.notEqual(refused.status, 0);
    assert.match(refused.stderr, new RegExp(missing));
  }
});

test("Off_needs_no_Mayan_setting", () => {
  const { stack, stderr } = config(genesis, { MAYAN_MODE: "off", MAYAN_BASE_URL: "http://left-over:8000" });
  assert.ok(stack, stderr);
  assert.deepEqual(mayanServices(stack), []);
  for (const name of ["api", "worker"]) assert.equal(stack.services[name].environment.Mayan__BaseUrl, "");
});

test("An_unknown_mode_is_refused", () => {
  assert.notEqual(config([...genesis, ...mayan], { MAYAN_MODE: "offf" }).status, 0);
});

test("Mayan_runs_without_Genesis", () => {
  const { stack, stderr } = config([...mayan, "AUTH_AUTHORITY"], {},
    ["deploy/mayan/compose.yml", "deploy/mayan/standalone.yml"]);
  assert.ok(stack, stderr);
  assert.deepEqual(Object.keys(stack.services), mayanServices(stack));
  assert.equal(stack.services.mayan.ports[0].host_ip, "127.0.0.1");
});
