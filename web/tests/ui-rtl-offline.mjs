// Phase 0 gate P9 proof (issue #50): ECharts usable in Arabic RTL, with every
// asset bundled and every non-localhost request aborted before it reaches the
// network. The TanStack Table grid proof became the #101 runtime Grid tests;
// the Puck proof moved to the #204 Page editor (web/tests/page-editor-rtl.mjs).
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
  chart: {},
};

try {
  await withOfflinePreview(baseUrl, summary.offline, async (page) => {
    await page.waitForFunction(() => typeof window.__uiRtlSpike?.readChart === "function");
    // Let late asset loads surface before judging offline.
    await delay(1_500);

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
