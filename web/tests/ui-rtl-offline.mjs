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

const log = (...args) => console.error("[ui-rtl-offline]", ...args);

async function startPreviewServer() {
  const vite = spawn(join(webRoot, "node_modules", ".bin", "vite"), ["preview", "--strictPort", "--port", String(port)], {
    cwd: webRoot,
    stdio: ["ignore", "pipe", "pipe"],
  });
  vite.stderr.on("data", (data) => log("vite:", String(data).trim()));
  for (let attempt = 0; attempt < 50; attempt++) {
    try {
      const response = await fetch(baseUrl);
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
    const isLocalHost = (hostname) => ["localhost", "127.0.0.1", "::1", "[::1]"].includes(hostname);
    context.on("response", (response) => {
      const url = new URL(response.url());
      if (isLocalHost(url.hostname) && response.status() >= 400) {
        sameOriginFailures.push({ url: response.url(), status: response.status() });
      }
    });
    await context.route("**/*", (route) => {
      const url = new URL(route.request().url());
      if (!isLocalHost(url.hostname)) {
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
    await page.waitForFunction(() => window.__uiRtlSpike?.chart !== null && window.__uiRtlSpike?.chart !== undefined);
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
    await page.locator("[data-testid='p9-sort-value']").click();
    const firstRowAfterDesc = await page.locator("[data-testid='p9-grid-row'] td").first().innerText();
    await page.locator("[data-testid='p9-sort-value']").click();
    const firstRowAfterAsc = await page.locator("[data-testid='p9-grid-row'] td").first().innerText();
    summary.grid = {
      direction: await page.locator("[data-testid='p9-grid']").evaluate((el) => getComputedStyle(el).direction),
      headers,
      headerCount: headers.length,
      rowCount: await page.locator("[data-testid='p9-grid-row']").count(),
      firstColumnIsRightmost: thRects.length > 1 && thRects[0].right > thRects[thRects.length - 1].right,
      firstRowBefore,
      firstRowAfterDesc,
      firstRowAfterAsc,
    };

    // --- ECharts (AC 1) ----------------------------------------------------
    const chart = page.locator("[data-testid='p9-chart']");
    await chart.hover({ position: { x: 230, y: 160 } });
    await delay(600);
    summary.chart = await page.evaluate(async () => {
      const facts = window.__uiRtlSpike.chart;
      const canvas = document.querySelector("[data-testid='p9-chart'] canvas");
      const tooltipHost = [...document.querySelectorAll("div")].find(
        (div) => div.style.position === "absolute" && div.textContent?.includes("حجم التداول"),
      );
      return {
        locale: facts.locale,
        firstCategory: facts.categories[0],
        yAxisPosition: facts.yAxisPosition,
        xAxisInverse: facts.xAxisInverse,
        canvasPixels: canvas ? canvas.width * canvas.height : 0,
        tooltipText: (await Promise.resolve(tooltipHost?.textContent)) ?? null,
      };
    });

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
    const frameBox = await page.locator("#preview-frame").boundingBox();
    await page.mouse.move(itemBox.x + itemBox.width / 2, itemBox.y + itemBox.height / 2);
    await page.mouse.down();
    const target = { x: frameBox.x + frameBox.width * 0.5, y: frameBox.y + frameBox.height * 0.5 };
    for (let step = 1; step <= 12; step++) {
      await page.mouse.move(
        itemBox.x + itemBox.width / 2 + ((target.x - itemBox.x - itemBox.width / 2) * step) / 12,
        itemBox.y + itemBox.height / 2 + ((target.y - itemBox.y - itemBox.height / 2) * step) / 12,
      );
      await delay(60);
    }
    await delay(400);
    await page.mouse.up();
    const dragWorked = await card
      .waitFor({ state: "visible", timeout: 8_000 })
      .then(() => true)
      .catch(() => false);
    if (dragWorked) {
      await card.click();
      await page.getByText("العنوان", { exact: true }).last().waitFor({ state: "visible", timeout: 8_000 }).catch(() => undefined);
    }
    summary.puck = {
      drawerDirection: await drawerItem.evaluate((el) => getComputedStyle(el).direction),
      drawerLabel: await drawerItem.innerText(),
      dragWorked,
      cardText: dragWorked ? await card.innerText() : null,
      contentCount: await page.evaluate(() => window.__uiRtlSpike.puckData?.content?.length ?? -1),
      editPanelHasArabicField: dragWorked
        ? await page
            .getByText("العنوان", { exact: true })
            .last()
            .isVisible()
            .catch(() => false)
        : false,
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
      // Chart: AR locale, Arabic categories, right-side value axis, inverted
      // x-axis (RTL reading order), real canvas pixels, Arabic tooltip.
      summary.chart.locale === "AR" &&
      summary.chart.firstCategory === "يناير" &&
      summary.chart.yAxisPosition === "right" &&
      summary.chart.xAxisInverse === true &&
      summary.chart.canvasPixels > 0 &&
      (summary.chart.tooltipText ?? "").includes("حجم التداول") &&
      // Puck: drawer in RTL, KPI card dragged in with Arabic content, edit
      // panel offers the Arabic field label.
      summary.puck.drawerDirection === "rtl" &&
      summary.puck.dragWorked &&
      (summary.puck.cardText ?? "").includes("صافي الأرباح") &&
      summary.puck.contentCount === 1 &&
      summary.puck.editPanelHasArabicField;
  } finally {
    await browser?.close();
    vite.kill();
  }
}

try {
  await main();
} catch (error) {
  summary.error = String(error?.stack ?? error);
}

console.log(JSON.stringify(summary, null, 2));
process.exit(summary.pass ? 0 : 1);
