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
  const browser = await chromium.launch();
  try {
    const context = await browser.newContext();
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
      const area = document.querySelector(".form-area");
      const input = document.querySelector(".form-area-renderer input");
      const label = document.querySelector(".form-area-renderer label");
      return {
        areaDirection: area ? getComputedStyle(area).direction : null,
        areaLang: area?.getAttribute("lang") ?? null,
        inputDirection: input ? getComputedStyle(input).direction : null,
        labelText: label?.textContent?.trim() ?? null,
      };
    });

    // --- Theme variables (AC 2, ADR-0021) ---------------------------------
    summary.theme = await page.evaluate(() => {
      const button = document.querySelector(".form-area-renderer .btn-primary");
      const input = document.querySelector(".form-area-renderer .form-control");
      return {
        primary: window.__formioSpike.theme.primary,
        buttonBackground: button ? getComputedStyle(button).backgroundColor : null,
        inputBorderRadius: input ? getComputedStyle(input).borderRadius : null,
        inputFont: input ? getComputedStyle(input).fontFamily : null,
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
    await page
      .locator(".form-area-renderer button[type='submit'], .form-area-renderer .btn-primary")
      .first()
      .click()
      .catch(() => {});
    await delay(500);
    summary.noeval.validationStillWorks = await page.evaluate(
      () =>
        document.querySelectorAll(
          ".form-area-renderer .is-invalid, .form-area-renderer .alert-danger, .form-area-renderer [class*='error']",
        ).length > 0,
    );

    // --- Builder lockdown (AC 3): no JS/logic editors in component settings -
    // The settings buttons are hover-only in the canvas; dispatch the click
    // directly instead of waiting for hover-only visibility.
    await page.evaluate(() => {
      document
        .querySelector(".form-area-builder .component-settings-button-edit")
        ?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    });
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
      "Advanced Conditions",
      "Custom Conditional",
    ];
    summary.lockdown.forbiddenTitles = forbidden.filter((title) => settingsText.includes(title));
    const paletteText = await page.locator(".form-area-builder").innerText();
    summary.lockdown.forbiddenPaletteItems = [
      "File",
      "Nested Form",
      "HTML Element",
      "Content",
      "Signature",
      "Survey",
      "Tags",
      "Address",
      "Password",
      "Phone Number",
      "Time",
      "Currency",
      "URL",
      "Url",
      "Edit Grid",
      "Data Grid",
      "Data Map",
    ].filter((title) => paletteText.includes(title));
    summary.lockdown.forbiddenKeys = await page.evaluate(() =>
      ["logic", "customConditional", "calculateValue", "customDefaultValue", "validate.custom", "validate.json"]
        .filter((key) => window.__formioSpike.editFormSettingKeys("textfield").includes(key)),
    );
    summary.lockdown.paletteHasAttachment = await page
      .locator(".form-area-builder")
      .getByText("مرفق (Attachment)")
      .first()
      .isVisible()
      .catch(() => false);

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
      summary.noeval.canary === null &&
      summary.noeval.validationStillWorks &&
      summary.lockdown.forbiddenTitles.length === 0 &&
      summary.lockdown.forbiddenKeys.length === 0 &&
      summary.lockdown.forbiddenPaletteItems.length === 0 &&
      summary.lockdown.paletteHasAttachment &&
      summary.attachment.rendered &&
      summary.attachment.inputDirection === "rtl" &&
      summary.theme.buttonBackground === "rgb(15, 118, 110)" &&
      (summary.theme.inputFont ?? "").includes("Geeza Pro") &&
      summary.corpus.every((testCase) => testCase.pass);
  } finally {
    await browser.close();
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
