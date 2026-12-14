// Phase 0 gate P9 proof (issue #50): TanStack Table and ECharts usable
// in Arabic RTL, with every asset bundled and every non-localhost
// request aborted before it reaches the network. The Puck proof moved to
// the #204 Page editor (web/tests/page-editor-rtl.mjs).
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
  });
} catch (error) {
  summary.error = String(error?.stack ?? error);
}

console.log(JSON.stringify(summary, null, 2));
process.exitCode = summary.error ? 1 : 0;
