// Phase 0 gate P4 proof (issue #46): Form.io offline, Arabic RTL, Bootstrap
// theme variables, custom JS impossible, custom Attachment component, and the
// shared validation parity corpus — all in real Chromium with every
// non-localhost request aborted before it reaches the network.
//
// Usage: node web/tests/formio-offline.mjs            (assumes `vite build` ran)
//        echo '{"port":4180}' | node web/tests/formio-offline.mjs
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
const repoRoot = join(webRoot, "..");

let stdinConfig = {};
try {
  stdinConfig = JSON.parse(readFileSync(0, "utf8"));
} catch {
  // no config piped; defaults below
}
const port = stdinConfig.port ?? 4179;
const baseUrl = `http://localhost:${port}`;
const corpus = JSON.parse(readFileSync(join(repoRoot, "forms", "validation-cases.json"), "utf8"));

const log = (...args) => console.error("[formio-offline]", ...args);

async function startPreviewServer() {
  const vite = spawn(join(webRoot, "node_modules", ".bin", "vite"), ["preview", "--strictPort", "--port", String(port)], {
    cwd: webRoot,
    stdio: ["ignore", "pipe", "pipe"],
  });
  vite.stderr.on("data", (data) => log("vite:", String(data).trim()));
  for (let attempt = 0; attempt < 50; attempt++) {
    try {
      const response = await fetch(baseUrl, { signal: AbortSignal.timeout(500) });
      if (response.ok) return vite;
    } catch {
      await delay(200);
    }
  }
  vite.kill();
  throw new Error(`vite preview did not come up on ${baseUrl}`);
}

const summary = {
  offline: { externalRequests: [], sameOriginFailures: [], consoleErrors: [], pageErrors: [] },
  rtl: {},
  theme: {},
  noeval: {},
  lockdown: { forbiddenTitles: [] },
  attachment: {},
  corpus: [],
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
    await page.waitForFunction(() => window.__formioSpike !== undefined);
    await page.waitForFunction(async () => {
      const handle = window.__formioSpike;
      await handle.builder;
      await handle.form;
      return true;
    });
    // Let late asset loads (fonts, lazy widgets) surface before judging offline.
    await delay(1_500);

    // --- RTL (AC 2) -------------------------------------------------------
    summary.rtl = await page.evaluate(() => {
      const root = document.querySelector("#p4-form-surface");
      const area = root.querySelector(".form-area");
      const input = root.querySelector(".form-area-renderer input");
      const label = root.querySelector(".form-area-renderer label");
      const inside = document.createElement("div");
      const outside = document.createElement("div");
      inside.className = outside.className = "ms-3";
      area.append(inside);
      document.body.append(outside);
      const spacing = {
        insideLeft: getComputedStyle(inside).marginLeft,
        insideRight: getComputedStyle(inside).marginRight,
        outsideLeft: getComputedStyle(outside).marginLeft,
        outsideRight: getComputedStyle(outside).marginRight,
      };
      inside.remove();
      outside.remove();
      return {
        areaDirection: area ? getComputedStyle(area).direction : null,
        areaLang: area?.getAttribute("lang") ?? null,
        inputDirection: input ? getComputedStyle(input).direction : null,
        labelText: label?.textContent?.trim() ?? null,
        ...spacing,
      };
    });

    // --- Theme variables (AC 2, ADR-0021) ---------------------------------
    summary.theme = await page.evaluate(async () => {
      const root = document.querySelector("#p4-form-surface");
      const button = root.querySelector(".form-area-renderer .btn-primary");
      const input = root.querySelector(".form-area-renderer .form-control");
      const fonts = await document.fonts.load('400 16px "Noto Sans Arabic"', "الاسم");
      return {
        primary: window.__formioSpike.theme.primary,
        buttonBackground: button ? getComputedStyle(button).backgroundColor : null,
        inputBorderRadius: input ? getComputedStyle(input).borderRadius : null,
        inputFont: input ? getComputedStyle(input).fontFamily : null,
        fontLoaded: fonts.some((font) => font.status === "loaded"),
      };
    });

    // --- noeval (AC 3): drive the malicious form, canaries must not fire ---
    summary.noeval = await page.evaluate(async () => {
      const form = await window.__formioSpike.maliciousForm;
      await form.setSubmission({ data: { name: "probe" } });
      await form.submit().catch(() => undefined);
      return { canary: window.__formioCanary ?? null };
    });

    // Validation is NOT JavaScript evaluation: the sample form (required
    // name, empty) must still show its browser errors under noeval.
    await page.locator(".form-area-renderer button[type='submit']").click();
    await page.locator(".form-area-renderer .is-invalid").first().waitFor();
    summary.noeval.validationStillWorks = true;

    // Verify actual builder settings and the merged edit schema for every palette type.
    await page.locator(".form-area-builder .component-settings-button-edit").first().dispatchEvent("click");
    await page.waitForSelector(".component-edit-container", { state: "visible" });
    const settingsText = await page.locator(".component-edit-container").innerText();
    await page
      .locator(".component-edit-container [ref='cancelButton'], .component-edit-container [ref='dialogClose']")
      .first()
      .click();
    await page.waitForSelector(".component-edit-container", { state: "detached" });
    const forbidden = [
      "Logic",
      "Custom Validation",
      "JSONLogic Validation",
      "Calculated Value",
      "Conditional",
    ];
    summary.lockdown.forbiddenTitles = forbidden.filter((title) => settingsText.includes(title));
    const offeredTypes = await page.locator(".form-area-builder [ref=\"sidebar-component\"][data-type]")
      .evaluateAll((elements) => elements.map((element) => element.dataset.type).sort());
    const supportedTypes = await page.evaluate(() => [...window.__formioSpike.supportedTypes].sort());
    summary.lockdown.offeredTypes = offeredTypes;
    summary.lockdown.paletteMatches = JSON.stringify(offeredTypes) === JSON.stringify(supportedTypes);
    summary.lockdown.paletteHasAttachment = offeredTypes.includes("attachment");
    summary.lockdown.forbiddenKeys = await page.evaluate(() => {
      const forbiddenKeys = [
        "logic", "conditional", "conditional.show", "conditional.when", "conditional.eq",
        "customConditional", "calculateValue", "customDefaultValue", "validate.custom", "validate.json",
        "dataSrc", "data.custom", "data.json", "data.url", "template",
      ];
      const spike = window.__formioSpike;
      return spike.supportedTypes.flatMap((type) =>
        spike.editFormSettingKeys(type)
          .filter((key) => forbiddenKeys.includes(key))
          .map((key) => type + ":" + key),
      );
    });

    const textarea = page.locator(".form-area-builder .formio-component-textarea");
    const paletteTextarea = page.locator(".form-area-builder [ref='sidebar-component'][data-type='textarea']");
    const firstField = page.locator(".form-area-builder .formio-component-name").first();
    await paletteTextarea.dragTo(firstField, { targetPosition: { x: 20, y: 8 } });
    await page.locator(".component-edit-container [ref='saveButton']").click();
    await page.waitForSelector(".component-edit-container", { state: "detached" });
    await textarea.waitFor({ state: "visible" });
    summary.lockdown.builderDragWorked = true;

    await page.evaluate(() => window.__formioSpike.renderPalette());

    // --- Custom Attachment component (AC 5) -------------------------------
    summary.attachment = await page.evaluate(() =>
      window.__formioSpike.renderProbe({ type: "attachment", key: "decisionDoc", label: "مرفق القرار", input: true }),
    );

    // --- Parity corpus (AC 4) ----------------------------------------------
    for (const testCase of corpus.cases) {
      const got = await page.evaluate(
        ([component, value]) => window.__formioSpike.runCase(component, value),
        [testCase.component, testCase.value],
      );
      const want = testCase.expect.errors;
      const pass = got.length === want.length && [...got].sort().join() === [...want].sort().join();
      summary.corpus.push({ name: testCase.name, pass, got, want });
    }

    const offlineOk =
      summary.offline.externalRequests.length === 0 &&
      summary.offline.sameOriginFailures.length === 0 &&
      summary.offline.consoleErrors.length === 0 &&
      summary.offline.pageErrors.length === 0;
    summary.pass =
      offlineOk &&
      summary.rtl.areaDirection === "rtl" &&
      summary.rtl.areaLang === "ar" &&
      summary.rtl.inputDirection === "rtl" &&
      summary.rtl.labelText?.includes("الاسم") &&
      summary.rtl.insideLeft === "0px" &&
      summary.rtl.insideRight === "16px" &&
      summary.rtl.outsideLeft === "0px" &&
      summary.rtl.outsideRight === "0px" &&
      summary.noeval.canary === null &&
      summary.noeval.validationStillWorks &&
      summary.lockdown.forbiddenTitles.length === 0 &&
      summary.lockdown.forbiddenKeys.length === 0 &&
      summary.lockdown.paletteMatches &&
      summary.lockdown.paletteHasAttachment &&
      summary.lockdown.builderDragWorked &&
      summary.attachment.rendered &&
      summary.attachment.inputDirection === "rtl" &&
      summary.attachment.label === "مرفق القرار" &&
      summary.theme.buttonBackground === "rgb(15, 118, 110)" &&
      summary.theme.inputBorderRadius === "8px" &&
      summary.theme.fontLoaded &&
      (summary.theme.inputFont ?? "").includes("Noto Sans Arabic") &&
      summary.corpus.every((testCase) => testCase.pass);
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
