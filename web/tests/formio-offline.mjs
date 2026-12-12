// Issue #70 (ADR-0017): runs forms/validation-cases.json against the real Form.io
// renderer in Chromium via Vite. The .NET side runs the same corpus in
// FormValidationConformanceTests; any disagreement between the two blocks a Release.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";
import { createServer } from "vite";

const webRoot = fileURLToPath(new URL("../", import.meta.url));

test("the browser Form.io renderer matches the shared validation corpus", async (t) => {
  const server = await createServer({
    root: webRoot,
    logLevel: "error",
    server: { host: "127.0.0.1", port: 0 },
  });
  await server.listen();
  t.after(() => server.close());

  const { port } = server.httpServer.address();
  const browser = await chromium.launch();
  t.after(() => browser.close());

  const page = await browser.newPage();
  const pageErrors = [];
  page.on("pageerror", (error) => pageErrors.push(error.message));
  await page.goto(`http://127.0.0.1:${port}/tests/formio-offline.html`);
  await page.waitForFunction(() => typeof window.runCorpus === "function");
  const results = await page.evaluate(() => window.runCorpus());

  const mismatches = results.filter(({ got, want }) =>
    got.length !== want.length || got.some((key, index) => key !== want[index]));
  for (const { name, got, want } of mismatches) {
    console.error(`case "${name}": browser returned [${got.join(", ")}], corpus expects [${want.join(", ")}]`);
  }
  assert.ok(results.length > 0, "the corpus ran no cases");
  assert.deepEqual(mismatches, []);
  assert.deepEqual(pageErrors, []);
});
