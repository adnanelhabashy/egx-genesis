// Issue #185: the built SPA and Form.io run under the platform CSP with the network blocked,
// and an injected inline script does not run.
import assert from "node:assert/strict";
import { test } from "node:test";
import { fulfillDocumentWithCsp, offlinePassed, offlineReport, withDistServer, withOfflineBrowser } from "./offline-browser.mjs";

const schema = {
  display: "form",
  entity: "Disclosure",
  components: [
    { type: "textfield", key: "name", label: "Name", input: true },
    { type: "button", key: "submit", label: "Submit", action: "submit" },
  ],
};

function fulfill(route, body) {
  return route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify(body),
  });
}

async function withCsp(offline, run) {
  await withDistServer(async (origin) => {
    await withOfflineBrowser(origin, offline, async (page) => {
      await page.addInitScript(() => {
        window.__cspViolations = [];
        document.addEventListener("securitypolicyviolation", (event) => {
          window.__cspViolations.push({
            directive: event.violatedDirective,
            blocked: event.blockedURI,
          });
        });
      });
      await page.route("**/*", fulfillDocumentWithCsp);
      await run(page, origin);
    });
  });
}

async function stubPlatform(page) {
  await page.route("**/bff/preferences", (route) => fulfill(route, { language: "en" }));
  await page.route("**/bff/csrf", (route) => fulfill(route, { token: "test-token" }));
  await page.route("**/bff/user", (route) => fulfill(route, { groups: [] }));
  await page.route("**/api/runtime/context", (route) => fulfill(route, {
    applicationId: "5eed0000-0000-4000-8000-000000000001",
    slug: "hr",
    name: "HR",
    partnerMode: "internal",
  }));
  await page.route("**/api/runtime/pages", (route) => fulfill(route, { items: [] }));
  await page.route("**/api/runtime/outage-notices", (route) => fulfill(route, { notices: [] }));
  await page.route("**/api/runtime/navigation", (route) => fulfill(route, { theme: null, menu: [], landingPage: null }));
  await page.route("**/api/runtime/forms/main", (route) => fulfill(route, {
    kind: "Form",
    key: "main",
    version: 1,
    content: JSON.stringify(schema),
  }));
  await page.route("**/api/design/applications", (route) => fulfill(route, {
    applications: [
      { id: "5eed0000-0000-4000-8000-000000000001", slug: "disclosure", name: "Disclosure", roles: ["creator"] },
    ],
  }));
  await page.route("**/api/design/applications/disclosure/definitions", (route) => fulfill(route, {
    definitions: [
      { kind: "Form", key: "main", draftRevision: 1, activeVersion: null, differsFromActive: false },
    ],
  }));
  await page.route("**/api/design/applications/disclosure/definitions/Form/main", (route) => fulfill(route, {
    content: JSON.stringify(schema),
    revision: 1,
    canEdit: true,
  }));
}

test("offline_browser_blocks_inline_script", async () => {
  const offline = offlineReport();
  await withCsp(offline, async (page, origin) => {
    // The deliberate violation sends one report; the test is not about the API.
    await page.route("**/api/csp-report", (route) => route.fulfill({ status: 204 }));
    await page.goto(`${origin}/runtime.html`);
    await page.locator("#root").waitFor();
    const ran = await page.evaluate(() => {
      const script = document.createElement("script");
      script.textContent = "window.__egxInline = 1";
      document.body.appendChild(script);
      return window.__egxInline ?? null;
    });
    assert.equal(ran, null);
    await page.waitForFunction(() => window.__cspViolations.some((entry) => entry.directive.startsWith("script-src")));
  });
});

test("Bundles_render_offline_under_csp", async () => {
  const offline = offlineReport();
  await withCsp(offline, async (page, origin) => {
    await stubPlatform(page);
    await page.goto(`${origin}/runtime.html`);
    await page.locator(".egx-renderer input").first().waitFor();

    await page.goto(`${origin}/studio.html?application=disclosure`);
    await page.getByRole("link", { name: "Form · main" }).click();
    await page.locator("[ref='sidebar-component']").first().waitFor();

    await page.goto(`${origin}/ui-rtl.html`);
    await page.locator("[data-testid='p9-chart'] canvas").first().waitFor();

    const violations = await page.evaluate(() => window.__cspViolations);
    assert.deepEqual(violations, [], JSON.stringify(violations));
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});
