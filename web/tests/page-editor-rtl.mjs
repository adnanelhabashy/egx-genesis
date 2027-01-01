// Studio Page editor (#204): Arabic RTL shell, mirrored drawer, pointer and
// keyboard reorder, breakpoints, accessibility-gated Save and Discard against
// the active Version — fully offline in real Chromium (ADR-0043, ADR-0050).
//
// Usage: node web/tests/page-editor-rtl.mjs   (assumes `vite build` ran)
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { setTimeout as delay } from "node:timers/promises";
import { expect } from "playwright/test";
import { offlineReport, withDistServer, withOfflineBrowser } from "./offline-browser.mjs";

const require = createRequire(import.meta.url);

const draftPage = {
  root: { component: "page", props: {} },
  components: {
    t1: { component: "text", version: 1, props: { text: "صافي الأرباح", headingLevel: 1 }, children: [] },
    t2: { component: "text", version: 1, props: { text: "تفاصيل الإفصاح", headingLevel: 2 }, children: [] },
  },
  roles: ["examiner"],
};

const activePage = {
  root: { component: "page", props: {} },
  components: {
    t1: { component: "text", version: 1, props: { text: "الإصدار النشط", headingLevel: 1 }, children: [] },
  },
  roles: ["examiner"],
};

const summary = { offline: offlineReport(), rtl: {}, keyboard: {}, save: {}, violations: [] };

try {
  await withDistServer(async (origin) => {
    await withOfflineBrowser(origin, summary.offline, async (page) => {
      const puts = [];
      let revision = 3;
      await page.route("**/bff/preferences", (route) => route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ language: "ar" }),
      }));
      await page.route("**/bff/csrf", (route) => route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ token: "test-token" }),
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
          { kind: "Page", key: "home", draftRevision: 3, activeVersion: 1, differsFromActive: true },
        ] }),
      }));
      await page.route("**/api/design/applications/disclosure/definitions/Page/home/active", (route) => route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ content: JSON.stringify(activePage), version: 1 }),
      }));
      await page.route("**/api/design/applications/disclosure/definitions/Page/home", (route) => {
        if (route.request().method() === "PUT") {
          const body = JSON.parse(route.request().postData() ?? "{}");
          puts.push(body);
          revision += 1;
          return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify({ revision }) });
        }
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ content: JSON.stringify(draftPage), revision: 3, canEdit: true }),
        });
      });

      await page.goto(`${origin}/studio/disclosure/Page/home`);
      const editor = page.getByTestId("page-editor");
      await editor.waitFor();
      await page.getByTestId("canvas-t1").waitFor();

      const drawerBox = await page.getByTestId("page-drawer").boundingBox();
      const canvasBox = await page.getByTestId("preview-canvas").boundingBox();
      if (!drawerBox || !canvasBox) throw new Error("Drawer or canvas is not visible");
      summary.rtl = {
        direction: await editor.getAttribute("dir"),
        language: await editor.getAttribute("lang"),
        drawerSide: await page.getByTestId("page-drawer").getAttribute("data-side"),
        drawerOnRight: drawerBox.x > canvasBox.x,
        paletteButtons: await page.locator("[data-testid='page-drawer'] [role='button']").allInnerTexts(),
      };
      assert.equal(summary.rtl.direction, "rtl");
      assert.equal(summary.rtl.language, "ar");
      assert.equal(summary.rtl.drawerSide, "start");
      assert.equal(summary.rtl.drawerOnRight, true, "RTL drawer must sit on the right of the canvas");
      assert.equal(summary.rtl.paletteButtons.length, 8);

      // Pointer drag from the palette into the canvas.
      const actionItem = page.getByTestId("drawer-item:action");
      const dropZone = page.locator("[data-puck-dropzone]").first();
      await actionItem.scrollIntoViewIfNeeded();
      const itemBox = await actionItem.boundingBox();
      const dropBox = await dropZone.boundingBox();
      if (!itemBox || !dropBox) throw new Error("Palette item or drop zone missing");
      await page.mouse.move(itemBox.x + itemBox.width / 2, itemBox.y + itemBox.height / 2);
      await page.mouse.down();
      const target = { x: dropBox.x + dropBox.width / 2, y: dropBox.y + dropBox.height - 8 };
      for (let step = 1; step <= 10; step++) {
        await page.mouse.move(
          itemBox.x + itemBox.width / 2 + ((target.x - itemBox.x - itemBox.width / 2) * step) / 10,
          itemBox.y + itemBox.height / 2 + ((target.y - itemBox.y - itemBox.height / 2) * step) / 10,
        );
        await delay(40);
      }
      await page.mouse.up();
      await page.locator("[data-testid^='canvas-'][data-component='action']").first().waitFor();

      // Keyboard drag alternative: Move up / Move down buttons on each canvas component.
      const orderBefore = await page.locator("[data-puck-dropzone] .egx-page-component").evaluateAll(
        (nodes) => nodes.map((node) => node.getAttribute("data-testid")),
      );
      const t1 = page.getByTestId("canvas-t1");
      await t1.click();
      const properties = page.getByTestId("page-properties");
      const canvasOrder = () => page.locator("[data-puck-dropzone] .egx-page-component").evaluateAll(
        (nodes) => nodes.map((node) => node.getAttribute("data-testid")),
      );
      const moveDown = properties.getByRole("button", { name: /نقل لأسفل/ });
      await moveDown.focus();
      await page.keyboard.press("Enter");
      await expect.poll(() => canvasOrder().then((order) => order[1])).toBe("canvas-t1");
      const orderAfterDown = await canvasOrder();
      await properties.getByRole("button", { name: /نقل لأعلى/ }).focus();
      await page.keyboard.press("Enter");
      await expect.poll(canvasOrder).toEqual(orderBefore);
      const orderAfterUp = await canvasOrder();
      summary.keyboard = { orderBefore, orderAfterDown, orderAfterUp };

      // Property panel + accessibility gate.
      await page.getByTestId("canvas-t2").click();
      await page.getByLabel("النص بالعربية", { exact: true }).fill("إجمالي الأرباح المعدل");
      await page.getByLabel("مستوى العنوان", { exact: true }).selectOption("4");
      await page.getByTestId("a11y-issues").waitFor();
      assert.equal(await page.getByRole("button", { name: "حفظ المسودة" }).isDisabled(), true);
      await page.getByLabel("مستوى العنوان", { exact: true }).selectOption("2");
      await page.getByTestId("a11y-issues").waitFor({ state: "detached" });
      assert.equal(await page.getByRole("button", { name: "حفظ المسودة" }).isEnabled(), true);

      // Breakpoint previews.
      for (const [testId, width] of [["preview-tablet", 768], ["preview-mobile", 375], ["preview-desktop", 1200]]) {
        await page.getByTestId(testId).click();
        const inlineSize = await page.getByTestId("preview-canvas").evaluate((el) => el.style.inlineSize);
        assert.equal(inlineSize, `${width}px`);
      }

      // Switch to English: drawer mirrors to the left, unsaved text survives.
      await page.getByRole("button", { name: /اللغة/ }).click();
      await page.getByRole("menuitemradio", { name: /English/ }).click();
      await page.waitForFunction(() => document.querySelector("[data-testid='page-editor']")?.getAttribute("dir") === "ltr");
      const ltrDrawer = await page.getByTestId("page-drawer").boundingBox();
      const ltrCanvas = await page.getByTestId("preview-canvas").boundingBox();
      if (!ltrDrawer || !ltrCanvas) throw new Error("LTR drawer or canvas missing");
      assert.equal(ltrDrawer.x < ltrCanvas.x, true, "LTR drawer must sit on the left of the canvas");
      assert.equal(await page.getByLabel("Text in Arabic", { exact: true }).inputValue(), "إجمالي الأرباح المعدل");
      await page.getByRole("button", { name: /Language/ }).click();
      await page.getByRole("menuitemradio", { name: /العربية/ }).click();
      await page.waitForFunction(() => document.querySelector("[data-testid='page-editor']")?.getAttribute("dir") === "rtl");

      // Save sends the loaded revision; Discard restores the active Version.
      await page.getByRole("button", { name: "حفظ المسودة" }).click();
      await page.getByText("تم حفظ المسودة.").waitFor();
      assert.equal(puts.length, 1);
      assert.equal(puts[0].expectedRevision, 3);
      assert.deepEqual(JSON.parse(puts[0].content).roles, ["examiner"]);
      assert.equal(JSON.parse(puts[0].content).components.t2.props.text.ar, "إجمالي الأرباح المعدل");

      await page.getByTestId("canvas-t1").click();
      await page.getByLabel("النص بالعربية", { exact: true }).fill("تغيير غير محفوظ");
      await page.getByRole("button", { name: "تجاهل التغييرات" }).click();
      await page.getByRole("button", { name: "تأكيد التجاهل" }).click();
      await page.getByText("الإصدار النشط", { exact: true }).first().waitFor();
      assert.equal(puts.length, 2);
      assert.equal(puts[1].expectedRevision, 4);
      assert.deepEqual(JSON.parse(puts[1].content), activePage);
      summary.save = { savedRevision: 4, discardedRevision: puts[1].expectedRevision };

      // WCAG 2.2 AA on the editor shell and canvas.
      await page.addScriptTag({ path: require.resolve("axe-core/axe.min.js") });
      const axe = await page.evaluate(async () => window.axe.run(
        document.querySelector("[data-testid='page-editor']"),
        { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] } },
      ));
      summary.violations = axe.violations.map((violation) => ({
        id: violation.id,
        impact: violation.impact,
        targets: violation.nodes.map((node) => node.target),
      }));
      assert.deepEqual(summary.violations, []);
    });
  });
} catch (error) {
  summary.error = String(error?.stack ?? error);
}

console.log(JSON.stringify(summary, null, 2));
process.exitCode = summary.error ? 1 : 0;
