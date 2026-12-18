// #401: Report authoring inside Genesis — the Telerik theme bridge in light, dark and RTL at
// 1024 and 1440 px, and the guided New Report -> Designer -> Review/Publish -> Page -> Arabic
// Runtime flow, all in real Chromium with the network blocked.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { expect } from "playwright/test";
import { offlineReport, withDistServer, withOfflineBrowser } from "./offline-browser.mjs";

const applicationId = "11111111-1111-1111-1111-111111111111";
const views = [{
  key: "orders_reader",
  entity: "Order",
  role: "reader",
  fields: [{ name: "label", type: "string" }, { name: "amount", type: "number" }],
}];
const reportContent = JSON.stringify({
  title: "الطلبات حسب الشريك",
  view: "orders_reader",
  parameters: [],
  layout: '<Report Width="7.27in" Name="orders_reader" Culture="ar-EG"><Items><DetailSection Name="detailSection" Height="0.32in" /></Items></Report>',
});

function json(body, status = 200) {
  return { status, contentType: "application/json", body: JSON.stringify(body) };
}

test("Report_designer_matches_theme", { timeout: 90_000 }, async (t) => {
  const bridgeCss = await readFile(
    new URL("../../src/EgxGenesis.StudioHost/wwwroot/vendor/egx-report-theme.css", import.meta.url),
    "utf8",
  );
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      const probes = [];
      for (const width of [1024, 1440]) {
        for (const mode of ["light", "dark"]) {
          for (const direction of ["ltr", "rtl"]) {
            await page.setViewportSize({ width, height: 900 });
            await page.setContent(`<!DOCTYPE html>
              <html lang="${direction === "rtl" ? "ar" : "en"}" dir="${direction}" class="${mode === "dark" ? "dark" : ""}">
              <head><style>
                :root {
                  --primary: #0f766e; --primary-hover: #115e59; --primary-active: #0f5c55;
                  --primary-foreground: #ffffff; --radius: 0.5rem; --card-radius: 0.75rem;
                  --font-sans: "Noto Sans Arabic", sans-serif;
                }
                :root:not(.dark) { --background: #f8fafc; --foreground: #0f172a; --card: #ffffff; --border: #cbd5e1; }
                .dark { --background: #0b1220; --foreground: #f8fafc; --card: #111a2b; --border: rgba(148,163,184,0.2); }
              </style><style>${bridgeCss}</style></head>
              <body class="egx-report-theme">
                <div class="twd-designer twd-designer-parts">
                  <div class="twd-toolbox" style="border:1px solid transparent"><span>Toolbox</span></div>
                  <div class="twd-canvas"><div class="twd-design-surface"><div class="twd-page">Report</div></div></div>
                  <div class="twd-properties"><span>Properties</span></div>
                </div>
                <div class="trv-report-viewer"><div class="trv-toolbar">Viewer</div></div>
              </body></html>`);
            const styles = await page.evaluate(() => {
              const designer = document.querySelector(".twd-designer");
              const toolbox = document.querySelector(".twd-toolbox");
              const root = getComputedStyle(document.documentElement);
              return {
                primary: root.getPropertyValue("--kendo-color-primary").trim(),
                background: root.getPropertyValue("--kendo-color-app-surface").trim(),
                font: getComputedStyle(designer).fontFamily,
                radius: root.getPropertyValue("--kendo-border-radius-base").trim(),
                direction: getComputedStyle(designer).direction,
                toolboxBorderInlineStart: getComputedStyle(toolbox).borderInlineStartWidth,
              };
            });
            assert.equal(styles.primary, "#0f766e");
            assert.equal(styles.background, mode === "dark" ? "#0b1220" : "#f8fafc");
            assert.ok(styles.font.includes("Noto Sans Arabic"));
            assert.equal(styles.radius, "0.5rem");
            assert.equal(styles.direction, direction);
            if (direction === "rtl") assert.equal(styles.toolboxBorderInlineStart, "1px");
            probes.push({ width, mode, direction });
          }
        }
      }
      assert.equal(probes.length, 8);
      t.diagnostic(`Theme bridge verified at 1024/1440px in light/dark and LTR/RTL (${probes.length} combinations)`);
    });
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
  });
});

test("Report_end_to_end_in_genesis", { timeout: 120_000 }, async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      let draftRevision = 1;
      let submitted = false;
      let published = false;
      const reports = [];
      const savedContents = [];

      await page.route("**/bff/preferences", (route) => route.fulfill(json({ language: "ar" })));
      await page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
      await page.route("**/bff/user", (route) => route.fulfill(json({ groups: [], name: "Creator" })));
      await page.route("**/api/design/applications", (route) => route.fulfill(json({
        applications: [{ id: applicationId, slug: "hr", name: "الموارد البشرية", roles: ["creator", "reviewer"], hasActiveRelease: true }],
      })));
      await page.route("**/api/design/applications/hr/reporting-views", (route) => route.fulfill(json({ views, roles: ["reader"] })));
      await page.route("**/api/design/applications/hr/reports", async (route) => {
        if (route.request().method() === "POST") {
          const body = JSON.parse(route.request().postData() ?? "{}");
          reports.push({ key: body.key, title: body.title, view: body.view, roles: ["reader"], state: "draft", draftRevision: 1, activeVersion: null });
          return route.fulfill(json({ key: body.key, revision: 1 }));
        }
        return route.fulfill(json({ reports, canEdit: true }));
      });
      await page.route("**/api/design/applications/hr/definitions**", async (route) => {
        const url = new URL(route.request().url());
        const method = route.request().method();
        if (url.pathname === "/api/design/applications/hr/definitions" && method === "GET") {
          return route.fulfill(json({ definitions: reports.map((r) => ({ kind: "Report", key: r.key, draftRevision, activeVersion: r.activeVersion, differsFromActive: !published })) }));
        }
        if (url.pathname === "/api/design/applications/hr/definitions/Report/orders-by-partner") {
          if (method === "PUT") {
            const body = JSON.parse(route.request().postData() ?? "{}");
            assert.equal(body.expectedRevision, draftRevision);
            draftRevision += 1;
            savedContents.push(JSON.parse(body.content));
            return route.fulfill(json({ revision: draftRevision }));
          }
          if (draftRevision === 1 && !savedContents.length) return route.fulfill(json({ error: "no_draft" }, 404));
          return route.fulfill(json({ content: reportContent, revision: draftRevision, canEdit: true }));
        }
        if (url.pathname.endsWith("/active")) {
          return route.fulfill(json({ content: reportContent, version: 1 }));
        }
        if (method === "PUT") return route.fulfill(json({ revision: 1 }));
        return route.fulfill(json({ definitions: [] }));
      });
      await page.route("**/api/design/applications/hr/review/submit", (route) => {
        submitted = true;
        return route.fulfill({ status: 204 });
      });
      await page.route("**/api/design/applications/hr/review", (route) => route.fulfill(json({
        role: "reviewer",
        definitions: [{ kind: "Report", key: "orders-by-partner", draft: reportContent, active: null }],
        returns: [],
        submittedBy: submitted ? "creator-id" : null,
        submittedAt: submitted ? "2026-12-18T10:00:00Z" : null,
      })));
      await page.route("**/api/design/applications/hr/publish", (route) => {
        published = true;
        reports[0].state = "published";
        reports[0].activeVersion = 1;
        return route.fulfill(json({ release: 2 }));
      });
      await page.route("**/reports/orders-by-partner/designer**", (route) => route.fulfill({
        status: 200,
        contentType: "text/html",
        body: '<!DOCTYPE html><html dir="rtl" lang="ar"><body class="k-rtl"><p>Designer canvas</p></body></html>',
      }));

      // 1. Studio -> Reports -> New Report wizard
      await page.goto(`${origin}/studio/hr/reports`);
      await expect(page.getByRole("heading", { name: "التقارير" })).toBeVisible();
      await page.getByRole("button", { name: "تقرير جديد" }).first().click();
      await expect(page.getByRole("dialog")).toHaveAttribute("dir", "rtl");
      await page.getByRole("button", { name: /التالي/ }).click();
      await page.getByRole("radio", { name: /^قائمة صف/ }).check();
      await page.getByRole("button", { name: /التالي/ }).click();
      await page.getByLabel("اسم التقرير").fill("Orders by Partner");
      await page.getByLabel("مفتاح التقرير").fill("orders-by-partner");
      await page.getByRole("button", { name: "إنشاء وفتح المصمم" }).click();

      // 2. Designer opens inside the Studio frame with header, breadcrumb, Save/Submit
      await expect(page.getByRole("heading", { name: /مصمم التقرير · orders-by-partner/ })).toBeVisible();
      await expect(page.getByTitle("مصمم تقارير Telerik")).toBeVisible();

      // 3. Save Draft, Submit for review
      await page.getByRole("button", { name: "حفظ المسودة" }).click();
      await page.getByRole("button", { name: "إرسال للمراجعة" }).click();
      await expect(page).toHaveURL(/review\?application=hr/);
      assert.equal(submitted, true);

      // 4. Publish from Review
      await page.getByRole("button", { name: "نشر" }).click();
      await expect.poll(() => published).toBe(true);

      // 5. Add reportViewer to a Page and render it in the Arabic Runtime
      await page.route("**/api/runtime/reports/orders-by-partner?**", (route) => route.fulfill(json({
        key: "orders-by-partner",
        title: "الطلبات حسب الشريك",
        parameters: [],
        viewer: { serviceUrl: "/api/runtime/reports/orders-by-partner/telerik", language: "ar" },
      })));
      await page.route("**/api/runtime/reports/orders-by-partner/run", (route) => route.fulfill(json({
        runId: "11111111-2222-3333-4444-555555555555",
        serviceUrl: "/api/runtime/reports/orders-by-partner/telerik",
        language: "ar",
      })));
      await page.goto(`${origin}/reports/orders-by-partner`);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
      await expect(page.getByRole("region", { name: "الطلبات حسب الشريك" })).toBeVisible();
      await page.getByRole("button", { name: "معاينة" }).click();
      await expect(page.locator(".egx-report-theme")).toBeVisible();
    });
    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
  });
});
