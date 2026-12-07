// Phase 0 gate P9 proof (issue #50): TanStack Table, ECharts and Puck
// usable in Arabic RTL, with every asset bundled and every non-localhost
// request aborted before it reaches the network.
//
// Usage: node web/tests/ui-rtl-offline.mjs            (assumes `vite build` ran)
//        echo '{"port":4181}' | node web/tests/ui-rtl-offline.mjs
//
// Prints browser observations as JSON. UiRtlOfflineTests asserts the P9
// acceptance criteria. An execution error exits nonzero.
import { setTimeout as delay } from "node:timers/promises";
import { offlineReport, previewUrl, withOfflinePreview } from "./offline-browser.mjs";

const baseUrl = previewUrl(4181, "/ui-rtl.html");

const summary = {
  offline: offlineReport(),
  grid: {},
  chart: {},
  puck: {},
};

try {
  await withOfflinePreview(baseUrl, summary.offline, async (page) => {
    await page.waitForSelector("[data-testid='p9-grid']");
    await page.waitForFunction(() => typeof window.__uiRtlSpike?.readChart === "function");
    // Let late asset loads surface before judging offline.
    await delay(1_500);

    // --- TanStack Table (AC 1) --------------------------------------------
    const headers = await page.locator("[data-testid='p9-grid'] thead th").allInnerTexts();
    const thRects = await page.locator("[data-testid='p9-grid'] thead th").evaluateAll((cells) =>
      cells.map((cell) => {
        const rect = cell.getBoundingClientRect();
        return { left: rect.left, right: rect.right };
      }),
    );
    const firstRowBefore = await page.locator("[data-testid='p9-grid-row'] td").first().innerText();
    const sortButton = page.locator("[data-testid='p9-sort-value']");
    const sortHeader = page.locator("[data-testid='p9-th-value']");
    await page.keyboard.press("Tab");
    const keyboardFocusVisible = await sortButton.evaluate((button) => {
      const style = getComputedStyle(button);
      return button.matches(":focus-visible") && style.outlineStyle !== "none" && style.outlineWidth !== "0px";
    });
    await page.keyboard.press("Enter");
    const firstRowAfterDesc = await page.locator("[data-testid='p9-grid-row'] td").first().innerText();
    const descSort = await sortHeader.getAttribute("aria-sort");
    await page.keyboard.press("Enter");
    const firstRowAfterAsc = await page.locator("[data-testid='p9-grid-row'] td").first().innerText();
    const ascSort = await sortHeader.getAttribute("aria-sort");
    summary.grid = {
      direction: await page.locator("[data-testid='p9-grid']").evaluate((el) => getComputedStyle(el).direction),
      firstHeader: headers[0],
      headerCount: headers.length,
      rowCount: await page.locator("[data-testid='p9-grid-row']").count(),
      firstColumnIsRightmost: thRects.length > 1 && thRects[0].right > thRects[thRects.length - 1].right,
      firstRowBefore,
      firstRowAfterDesc,
      firstRowAfterAsc,
      keyboardFocusVisible,
      descSort,
      ascSort,
    };

    // --- ECharts (AC 1) ----------------------------------------------------
    const chart = page.locator("[data-testid='p9-chart']");
    await chart.hover({ position: { x: 230, y: 160 } });
    const tooltip = chart.getByText("حجم التداول", { exact: true });
    await tooltip.waitFor({ state: "visible" });
    summary.chart = {
      ...await page.evaluate(() => window.__uiRtlSpike.readChart()),
      description: await chart.getAttribute("aria-label"),
      canvasPixels: await chart.locator("canvas").first().evaluate((canvas) => canvas.width * canvas.height),
      tooltipText: await tooltip.textContent(),
    };

    // --- Puck (AC 1) -------------------------------------------------------
    // Puck renders the canvas inside a srcdoc iframe (#preview-frame); the
    // drawer and edit panel stay in the main document.
    const drawerItem = page.locator("[data-testid='drawer-item:KpiCard']");
    await drawerItem.waitFor({ state: "visible" });
    const frame = page.frameLocator("#preview-frame");
    const card = frame.locator("[data-testid='p9-kpi-card']").first();
    // dnd-kit needs a real pointer sequence: press, move in steps over the
    // iframe canvas (the dropzone only gains height while a drag hovers it),
    // then release.
    // page.mouse works in viewport coordinates; the editor sits below the
    // fold, so bring it fully into view before reading boxes.
    await page.locator("[data-testid='p9-puck']").scrollIntoViewIfNeeded();
    const itemBox = await drawerItem.boundingBox();
    const dropZone = frame.getByTestId("p9-puck-canvas").locator("[data-puck-dropzone]").first();
    const dropBox = await dropZone.boundingBox();
    if (!itemBox || !dropBox) throw new Error("The Puck drawer or canvas drop zone is not visible");
    await page.mouse.move(itemBox.x + itemBox.width / 2, itemBox.y + itemBox.height / 2);
    await page.mouse.down();
    const target = { x: dropBox.x + dropBox.width / 2, y: dropBox.y + dropBox.height / 2 };
    for (let step = 1; step <= 12; step++) {
      await page.mouse.move(
        itemBox.x + itemBox.width / 2 + ((target.x - itemBox.x - itemBox.width / 2) * step) / 12,
        itemBox.y + itemBox.height / 2 + ((target.y - itemBox.y - itemBox.height / 2) * step) / 12,
      );
      await delay(60);
    }
    await delay(400);
    await page.mouse.up();
    await card.waitFor({ state: "visible" });
    const cardText = await card.innerText();
    await card.click();
    const titleInput = page.getByRole("textbox", { name: "العنوان", exact: true });
    await titleInput.waitFor({ state: "visible" });
    const editedTitle = "إجمالي الأرباح";
    await titleInput.fill(editedTitle);
    await titleInput.press("Tab");
    await card.getByText(editedTitle, { exact: true }).waitFor({ state: "visible" });
    const canvas = frame.getByTestId("p9-puck-canvas");
    summary.puck = {
      drawerDirection: await drawerItem.evaluate((el) => getComputedStyle(el).direction),
      canvasDirection: await canvas.evaluate((el) => getComputedStyle(el).direction),
      canvasLanguage: await canvas.getAttribute("lang"),
      cardText,
      editedTitle: await card.getByText(editedTitle, { exact: true }).textContent(),
      contentCount: await page.evaluate(() => window.__uiRtlSpike.puckData?.content?.length ?? -1),
    };
  });
} catch (error) {
  summary.error = String(error?.stack ?? error);
}

console.log(JSON.stringify(summary, null, 2));
process.exitCode = summary.error ? 1 : 0;
