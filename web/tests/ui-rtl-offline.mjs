// Phase 0 gate P9 proof (issue #50): TanStack Table, ECharts and Puck
// usable in Arabic RTL, with every asset bundled and every non-localhost
// request aborted before it reaches the network.
//
// Usage: node web/tests/ui-rtl-offline.mjs            (assumes `vite build` ran)
//        echo '{"port":4181}' | node web/tests/ui-rtl-offline.mjs
//
// Prints one JSON summary object on stdout (consumed by the .NET spike
// fixture); diagnostics go to stderr. Exit code 0 iff every check passes.
import { readFileSync } from "node:fs";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";
import { dirname, join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { chromium } from "playwright/test";

const webRoot = join(dirname(fileURLToPath(import.meta.url)), "..");

let stdinConfig = {};
try {
  stdinConfig = JSON.parse(readFileSync(0, "utf8"));
} catch {
  // no config piped; defaults below
}
const port = stdinConfig.port ?? 4181;
const baseUrl = `http://localhost:${port}/ui-rtl.html`;

const allowedOrigin = new URL(baseUrl).origin;
const log = (...args) => console.error("[ui-rtl-offline]", ...args);

async function startPreviewServer() {
  const vite = spawn(join(webRoot, "node_modules", ".bin", "vite"), ["preview", "--strictPort", "--port", String(port)], {
    cwd: webRoot,
    stdio: ["ignore", "ignore", "pipe"],
  });
  let spawnError;
  vite.on("error", (error) => { spawnError = error; });
  vite.stderr.on("data", (data) => log("vite:", String(data).trim()));
  for (let attempt = 0; attempt < 50; attempt++) {
    if (spawnError) throw spawnError;
    if (vite.exitCode !== null) throw new Error("Vite preview exited before it was ready");
    try {
      const response = await fetch(baseUrl, { signal: AbortSignal.timeout(500) });
      if (response.ok) return vite;
    } catch {
      // server not up yet
    }
    await delay(100);
  }
  vite.kill();
  throw new Error(`vite preview did not come up on ${baseUrl}`);
}

const summary = {
  offline: { externalRequests: [], sameOriginFailures: [], consoleErrors: [], pageErrors: [] },
  grid: {},
  chart: {},
  puck: {},
  pass: false,
};

async function main() {
  const vite = await startPreviewServer();
  let browser;
  try {
    browser = await chromium.launch();
    const context = await browser.newContext({ serviceWorkers: "block" });
    const { externalRequests, sameOriginFailures } = summary.offline;
    context.on("response", (response) => {
      if (new URL(response.url()).origin === allowedOrigin && response.status() >= 400) {
        sameOriginFailures.push({ url: response.url(), status: response.status() });
      }
    });
    context.on("requestfailed", (request) => {
      if (new URL(request.url()).origin === allowedOrigin) {
        sameOriginFailures.push({ url: request.url(), error: request.failure()?.errorText });
      }
    });
    await context.route("**/*", (route) => {
      const url = new URL(route.request().url());
      if (url.origin !== allowedOrigin) {
        externalRequests.push({ url: url.toString(), type: route.request().resourceType() });
        return route.abort();
      }
      return route.continue();
    });

    const page = await context.newPage();
    page.setDefaultTimeout(20_000);
    page.on("pageerror", (error) => summary.offline.pageErrors.push(error.message));
    page.on("console", (message) => {
      if (message.type() === "error") summary.offline.consoleErrors.push(message.text());
    });

    await page.goto(baseUrl);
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
      headers,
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

    const offlineOk =
      summary.offline.externalRequests.length === 0 &&
      summary.offline.sameOriginFailures.length === 0 &&
      summary.offline.consoleErrors.length === 0 &&
      summary.offline.pageErrors.length === 0;
    summary.pass =
      offlineOk &&
      // Grid: RTL container, Arabic headers, visual RTL column order, sorting
      // interaction changes the first row (desc = highest value, asc = lowest).
      summary.grid.direction === "rtl" &&
      summary.grid.headerCount === 3 &&
      summary.grid.headers[0] === "الشركة" &&
      summary.grid.rowCount === 4 &&
      summary.grid.firstColumnIsRightmost &&
      summary.grid.firstRowAfterDesc === "الوادي لصناعة السكر" &&
      summary.grid.firstRowAfterAsc === "النيل للاتصالات" &&
      summary.grid.keyboardFocusVisible &&
      summary.grid.descSort === "descending" &&
      summary.grid.ascSort === "ascending" &&
      // Chart: generated Arabic description, right-side axis, RTL category
      // coordinates, real canvas pixels and Arabic tooltip.
      (summary.chart.description ?? "").startsWith("هذا رسم بياني") &&
      summary.chart.description.includes("4.2") &&
      summary.chart.firstCategory === "يناير" &&
      summary.chart.yAxisPosition === "right" &&
      summary.chart.firstCategoryIsRightmost &&
      summary.chart.canvasPixels > 0 &&
      (summary.chart.tooltipText ?? "").includes("حجم التداول") &&
      // Puck: insert and edit an Arabic card in the RTL preview.
      summary.puck.drawerDirection === "rtl" &&
      summary.puck.canvasDirection === "rtl" &&
      summary.puck.canvasLanguage === "ar" &&
      (summary.puck.cardText ?? "").includes("صافي الأرباح") &&
      summary.puck.contentCount === 1 &&
      summary.puck.editedTitle === "إجمالي الأرباح";
  } finally {
    try {
      await browser?.close();
    } finally {
      vite.kill();
    }
  }
}

try {
  await main();
} catch (error) {
  summary.error = String(error?.stack ?? error);
}

console.log(JSON.stringify(summary, null, 2));
process.exit(summary.pass ? 0 : 1);
