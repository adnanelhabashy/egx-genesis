// The failover drill only runs at night, so a setting it lacks is caught here (#536).
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";

const read = (path) => readFileSync(new URL(path, import.meta.url), "utf8");

test("Failover_drill_sets_every_required_host_setting", () => {
  const required = new Set(
    [...read("../../deploy/compose.yml").matchAll(/\$\{([A-Z0-9_]+):\?/g)].map((match) => match[1]));
  const env = read("../drills/failover.sh").match(/cat > "\$work\/\$name\.env" <<EOF\n([\s\S]*?)\nEOF\n/);
  assert.ok(env, "the drill no longer writes $work/$name.env from a heredoc");
  const set = new Set([...env[1].matchAll(/^([A-Z0-9_]+)=./gm)].map((match) => match[1]));

  assert.ok(required.has("INTEGRATIONS_CONNECTION_STRING"), "the required settings were not read");
  assert.deepEqual([...required].filter((name) => !set.has(name)), []);
});
