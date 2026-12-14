// Issue #219 (ADR-0035): a production-profile build emits the Runtime entry alone. A Studio
// entry added to it fails here, before any host serves it.
import assert from "node:assert/strict";
import { readdir, readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import { after, test } from "node:test";
import { fileURLToPath } from "node:url";
import { build } from "vite";
const web = fileURLToPath(new URL("..", import.meta.url));
const outDir = join(web, "dist-production");
after(() => rm(outDir, { recursive: true, force: true }));
test("Production_has_no_studio_routes", async () => {
  process.env.EGX_BUNDLE_ENTRY = "runtime.html";
  await build({ root: web, build: { outDir, emptyOutDir: true } });
  const manifest = (await readdir(outDir)).filter((name) => name.endsWith(".html")).sort();
  assert.deepEqual(manifest, ["runtime.html"]);
  assert.match(await readFile(join(outDir, "runtime.html"), "utf8"), /\/assets\/[^"]+\.js/);
});
