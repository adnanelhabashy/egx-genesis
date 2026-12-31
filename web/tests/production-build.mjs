// Issue #219 (ADR-0035): a production-profile build emits the Runtime entry and the public
// Email Approval shell (ADR-0061), never the Studio. A Studio entry added to it fails here,
// before any host serves it. The bundle base is the /runtime/ prefix the load balancer strips.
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
  process.env.EGX_BUNDLE_BASE = "/runtime/";
  process.env.EGX_BUNDLE_ENTRY = "runtime.html";
  await build({ root: web, build: { outDir, emptyOutDir: true } });
  const manifest = (await readdir(outDir)).filter((name) => name.endsWith(".html")).sort();
  assert.deepEqual(manifest, ["runtime.html", "sign.html"]);
  assert.match(await readFile(join(outDir, "runtime.html"), "utf8"), /\/runtime\/assets\/[^"]+\.js/);
  assert.match(await readFile(join(outDir, "sign.html"), "utf8"), /\/runtime\/assets\/[^"]+\.js/);
});
