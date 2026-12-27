// Licence_gate: the Code Plugin licence gate of scripts/check-plugin-licences.sh
// (ADR-0050, ADR-0056, #163).
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const script = fileURLToPath(new URL("../check-plugin-licences.sh", import.meta.url));
const root = fileURLToPath(new URL("../../", import.meta.url));
const sample = fileURLToPath(new URL("../../samples/EgxGenesis.SamplePlugin/plugin.json", import.meta.url));

function check(manifest) {
  return spawnSync("bash", [script, manifest], { encoding: "utf8" });
}

test("Shipped_plugin_manifests_pass", () => {
  for (const path of [
    "plugins/money-round/plugin.json",
    "plugins/stars/plugin.json",
    "samples/EgxGenesis.SamplePlugin/plugin.json",
  ]) {
    const result = check(join(root, path));
    assert.equal(result.status, 0, `${path}: ${result.stdout}${result.stderr}`);
  }
});

test("Licence_gate", () => {
  const dir = mkdtempSync(join(tmpdir(), "egx-plugin-"));
  try {
    const manifest = join(dir, "plugin.json");

    // The sample plugin's MIT licence is on the ADR-0050 allowlist.
    writeFileSync(manifest, readFileSync(sample));
    const allowed = check(manifest);
    assert.equal(allowed.status, 0, allowed.stdout + allowed.stderr);

    // A licence outside the allowlist is rejected with the plugin id and licence.
    const proprietary = JSON.parse(readFileSync(sample, "utf8"));
    proprietary.licence = "Proprietary";
    writeFileSync(manifest, JSON.stringify(proprietary, null, 2));
    const rejected = check(manifest);
    assert.equal(rejected.status, 1);
    assert.match(rejected.stdout + rejected.stderr,
      /plugin egx\.audit-note: licence Proprietary is not allowed/);

    // AGPL-3.0 is only for separate services, never a compiled-in Code Plugin.
    proprietary.licence = "AGPL-3.0";
    writeFileSync(manifest, JSON.stringify(proprietary, null, 2));
    const agpl = check(manifest);
    assert.equal(agpl.status, 1);
    assert.match(agpl.stdout + agpl.stderr,
      /plugin egx\.audit-note: licence AGPL-3\.0 is not allowed/);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
