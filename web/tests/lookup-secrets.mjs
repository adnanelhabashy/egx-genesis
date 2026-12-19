// Issue #234: Data Source credentials and SQL never reach the browser bundle. The sentinel is
// also the one FakeDataOperation and No_secrets_or_sql use; scan the built Vite output for it.
import assert from "node:assert/strict";
import { readdir, readFile } from "node:fs/promises";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const dist = fileURLToPath(new URL("../dist/", import.meta.url));
const sentinel = "lookup-secret-sentinel";

async function files(directory) {
  const entries = await readdir(directory, { withFileTypes: true });
  const found = [];
  for (const entry of entries) {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) found.push(...await files(path));
    else found.push(path);
  }
  return found;
}

test("Bundle_and_response_have_no_secrets", async () => {
  const built = await files(dist);
  const scanned = built.filter((path) =>
    path.endsWith(".js") || path.endsWith("runtime.html"));
  assert.ok(scanned.some((path) => path.endsWith("runtime.html")), "runtime.html is missing from web/dist");
  assert.ok(scanned.some((path) => path.endsWith(".js")), "no JavaScript was found in web/dist");

  for (const path of scanned) {
    const content = await readFile(path, "utf8");
    assert.equal(content.includes(sentinel), false, `${path} contains the Data Operation sentinel`);
  }
});
