import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { test } from "node:test";
import { chromium } from "playwright/test";
import { withDistServer, withOfflineBrowser, offlineReport } from "./offline-browser.mjs";
import { pages } from "./pages.mjs";

const require = createRequire(import.meta.url);
const schema = {
  display: "form",
  entity: "Disclosure",
  components: [
    { type: "textfield", key: "name", label: "Name", input: true },
    { type: "button", key: "submit", label: "Submit", action: "submit" },
  ],
};

async function axeViolations(page) {
  await page.addScriptTag({ path: require.resolve("axe-core/axe.min.js") });
  const result = await page.evaluate(async () => window.axe.run(document, {
    runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] },
  }));
  return result.violations;
}

function isBaselined(baseline, pageName, violation) {
  return violation.nodes.length > 0 && violation.nodes.every((node) =>
    baseline.some((entry) => entry.page === pageName && entry.id === violation.id
      && node.target.some((selector) => selector.startsWith(entry.targetPrefix))));
}

test("a11y_baseline", async (t) => {
  const baseline = JSON.parse(await readFile(new URL("./a11y-baseline.json", import.meta.url), "utf8"));
  await withDistServer(async (origin) => {
    const browser = await chromium.launch();
    t.after(() => browser.close());

    for (const locale of ["ar", "en"]) {
      for (const entry of pages) {
        const offline = offlineReport();
        const page = await browser.newPage({ locale: locale === "ar" ? "ar-EG" : "en-US" });
        page.setDefaultTimeout(20_000);
        page.on("pageerror", (error) => offline.pageErrors.push(error.message));
        await page.route("**/api/runtime/context", (route) => route.fulfill({
          status: 404,
          contentType: "application/json",
          body: JSON.stringify({ error: "not_an_application_host" }),
        }));
        await page.route("**/api/tasks**", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify(route.request().method() === "GET" ? [{
            id: "5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f",
            applicationId: "5eed0000-0000-4000-8000-000000000001",
            name: "Review disclosure",
            revision: 1,
            state: "Queued",
            assignmentRule: "role",
            assigneeId: null,
            assignmentRole: "examiner",
            claimedBy: null,
          }] : {}),
        }));
        await page.route("**/bff/preferences", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ language: locale }),
        }));
        await page.route("**/api/runtime/navigation", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ theme: null, menu: [], landingPage: null }),
        }));
        await page.route("**/api/runtime/forms/main", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ kind: "Form", key: "main", version: 1, content: JSON.stringify(schema) }),
        }));
        await page.route("**/api/design/applications", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ applications: [
            { id: "5eed0000-0000-4000-8000-000000000001", slug: "disclosure", name: "Disclosure", roles: ["creator"] },
          ] }),
        }));
        await page.route("**/api/design/applications/disclosure/definitions", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ definitions: [
            { kind: "Form", key: "main", draftRevision: 1, activeVersion: null, differsFromActive: false },
            { kind: "DataModel", key: "Disclosure", draftRevision: 1, activeVersion: null, differsFromActive: false },
          ] }),
        }));
        await page.route("**/api/design/applications/disclosure/definitions/Form/main", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ content: JSON.stringify(schema), revision: 1, canEdit: true }),
        }));
        await page.route("**/api/design/applications/disclosure/definitions/DataModel/Disclosure", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            content: JSON.stringify({ fields: [{ name: "amount", type: "number", required: true }] }),
            revision: 1,
            canEdit: true,
          }),
        }));
        try {
          await page.goto(`${origin}${entry.path}`);
          await page.waitForLoadState("networkidle");
          const violations = await axeViolations(page);
          const unexpected = violations.filter((violation) => !isBaselined(baseline, entry.name, violation));
          assert.deepEqual(unexpected, [], `${entry.name} (${locale}): ${JSON.stringify(unexpected)}`);
          assert.deepEqual(offline.pageErrors, []);
        } finally {
          await page.close();
        }
      }
    }
  });
});

test("a11y_detects_violation", async () => {
  const baseline = JSON.parse(await readFile(new URL("./a11y-baseline.json", import.meta.url), "utf8"));
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      await page.goto(`${origin}/runtime.html`);
      await page.setContent("<!doctype html><html lang='en'><head><title>Fixture</title></head><body><main><input type='text'></main></body></html>");
      const violations = await axeViolations(page);
      const unlabelled = violations.filter((violation) => violation.id === "label");
      assert.equal(unlabelled.length, 1, "axe must report the unlabelled input");
      assert.equal(isBaselined(baseline, "fixture", unlabelled[0]), false);
    });
  });
});
