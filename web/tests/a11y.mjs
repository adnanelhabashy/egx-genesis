import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { test } from "node:test";
import { chromium } from "playwright/test";
import { withDistServer, withOfflineBrowser, offlinePassed, offlineReport } from "./offline-browser.mjs";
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
        await page.route(/\/api\/design\/applications\/disclosure\/plugins\?kind=FormComponent$/, (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ keys: [] }),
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
        await page.route("**/api/records/disclosure/mine**", (route) => route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            items: [{
              id: "6f1c2a44-3b7e-4b0e-9a2f-1f7f2f0c9d11",
              reference: "DISC-2026-000123",
              title: "Board meeting minutes",
              submittedAt: "2026-12-11T09:00:00Z",
              status: "Submitted",
              receipt: {
                submissionNo: 1,
                submittedAt: "2026-12-11T09:00:00Z",
                contentHash: "sha256:5f0c1e6f0f6e1c9c2a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f",
              },
              returnNote: null,
            }],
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

test("data grid passes axe and exposes row controls in ar and en", { timeout: 90_000 }, async () => {
  const applicationId = "5eed0000-0000-4000-8000-000000000001";
  const taskId = "5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f";
  const recordId = "6f1c2a44-3b7e-4b0e-9a2f-1f7f2f0c9d11";
  for (const locale of ["ar", "en"]) {
    await withDistServer(async (origin) => {
      const offline = offlineReport();
      await withOfflineBrowser(origin, offline, async (page) => {
        const schema = {
          display: "form",
          entity: "Invoice",
          components: [
            {
              type: "datagrid", key: "lines", label: locale === "ar" ? "البنود" : "Lines",
              initEmpty: true, reorder: true, validate: { minLength: 0, maxLength: 5 },
              components: [
                { type: "textfield", key: "sku", label: locale === "ar" ? "الصنف" : "SKU" },
                { type: "number", key: "amount", label: locale === "ar" ? "المبلغ" : "Amount" },
              ],
            },
            { type: "button", key: "submit", label: locale === "ar" ? "إرسال" : "Submit", action: "submit" },
          ],
        };
        const json = (body) => ({
          status: 200, contentType: "application/json", body: JSON.stringify(body),
        });
        await page.route("**/bff/preferences", (route) => route.fulfill(json({ language: locale })));
        await page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
        await page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
        await page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
        await page.route("**/api/runtime/context", (route) => route.fulfill(json({
          applicationId, slug: "hr", name: "HR", partnerMode: "internal",
        })));
        await page.route("**/api/runtime/navigation", (route) => route.fulfill(json({
          theme: null, menu: [], landingPage: null,
        })));
        await page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
        await page.route(`**/api/tasks/${taskId}**`, (route) => route.fulfill(json({
          task: {
            id: taskId, applicationId, name: locale === "ar" ? "مراجعة الفاتورة" : "Review invoice",
            revision: 1, state: "Claimed", formKey: "invoice.review", formVersion: 1,
            recordId, allowedOutcomes: ["Accept"],
          },
          formSchema: schema,
          record: {
            id: recordId, entity: "Invoice", revision: 1, dataModelVersion: 1,
            data: {
              lines: [
                { _rowId: "a1f4a4a4-1111-4444-8444-000000000001", sku: "A", amount: 10 },
                { _rowId: "a1f4a4a4-1111-4444-8444-000000000002", sku: "B", amount: 20 },
              ],
            },
          },
          allowedOutcomes: ["Accept"],
          writableFields: ["lines", "lines.sku", "lines.amount"],
          processing: false,
        })));

        await page.goto(`${origin}/tasks/${taskId}`);
        await page.locator(".egx-renderer table.datagrid-table").waitFor();
        const headers = await page.locator(".egx-renderer thead th").evaluateAll((cells) =>
          cells.map((cell) => ({ scope: cell.getAttribute("scope"), text: cell.textContent.trim() })));
        assert.ok(headers.every((header) => header.scope === "col"), JSON.stringify(headers));

        // Form.io redraws the table while it loads, so both headers are read in one step.
        const columns = await page.waitForFunction(() => {
          const boxes = [...document.querySelectorAll(".egx-renderer thead th")].map((cell) => cell.getBoundingClientRect());
          return boxes.length > 2 && boxes[1].width > 0 && boxes[2].width > 0 ? { first: boxes[1].x, second: boxes[2].x } : null;
        });
        const { first, second } = await columns.jsonValue();
        if (locale === "ar") assert.ok(first > second, "RTL columns run right to left");
        else assert.ok(first < second, "LTR columns run left to right");

        const sku = locale === "ar" ? "الصنف" : "SKU";
        assert.equal(await page.getByLabel(`${sku}${locale === "ar" ? "، الصف" : ", row"} 1`).inputValue(), "A");
        const moveUp = locale === "ar" ? "نقل الصف 2 لأعلى" : "Move row 2 up";
        assert.equal(await page.getByRole("button", { name: moveUp }).count(), 1);
        const remove = locale === "ar" ? "حذف الصف 1" : "Remove row 1";
        assert.equal(await page.getByRole("button", { name: remove }).count(), 1);
        const add = locale === "ar" ? "إضافة صف 3" : "Add row 3";
        assert.equal(await page.getByRole("button", { name: add }).count(), 1);

        const violations = await axeViolations(page);
        assert.deepEqual(violations, [], `${locale}: ${JSON.stringify(violations)}`);
      });
      assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
    });
  }
});

test("stars component passes axe in ar and en", { timeout: 90_000 }, async () => {
  for (const locale of ["ar", "en"]) {
    await withDistServer(async (origin) => {
      const offline = offlineReport();
      await withOfflineBrowser(origin, offline, async (page) => {
        const schema = {
          display: "form",
          entity: "Review",
          components: [
            { type: "stars", key: "rating", label: locale === "ar" ? "التقييم" : "Rating" },
            { type: "button", key: "submit", label: locale === "ar" ? "إرسال" : "Submit", action: "submit" },
          ],
        };
        const json = (body) => ({
          status: 200, contentType: "application/json", body: JSON.stringify(body),
        });
        await page.route("**/bff/preferences", (route) => route.fulfill(json({ language: locale })));
        await page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
        await page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
        await page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
        await page.route("**/api/runtime/context", (route) => route.fulfill(json({
          applicationId: "5eed0000-0000-4000-8000-000000000001",
          slug: "review", name: "Review", partnerMode: "internal",
        })));
        await page.route("**/api/runtime/entry-points", (route) => route.fulfill(json({ items: [] })));
        await page.route("**/api/runtime/forms/main", (route) => route.fulfill(json({
          kind: "Form", key: "main", version: 1, content: JSON.stringify(schema),
        })));
        await page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
        await page.route("**/api/runtime/navigation", (route) => route.fulfill(json({
          theme: null, menu: [], landingPage: null,
        })));
        await page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));

        await page.goto(`${origin}/runtime.html`);
        await page.locator("fieldset.egx-stars").waitFor();
        assert.equal(await page.locator("fieldset.egx-stars input[type='radio']").count(), 6);
        assert.equal(await page.locator("fieldset.egx-stars legend").innerText(),
          locale === "ar" ? "التقييم" : "Rating");
        const first = await page.locator(".egx-star-option").nth(0).boundingBox();
        const second = await page.locator(".egx-star-option").nth(1).boundingBox();
        if (locale === "ar") assert.ok(first.x > second.x, "Arabic stars run right to left");
        else assert.ok(first.x < second.x, "English stars run left to right");

        const violations = await axeViolations(page);
        assert.deepEqual(violations, [], `${locale}: ${JSON.stringify(violations)}`);
      });
      assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
    });
  }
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
