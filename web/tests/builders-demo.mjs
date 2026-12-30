// Builders demo (#107): a Creator builds, publishes and uses a new Application in the browser,
// then a member with fewer permissions opens it. No software release and no request leaves the
// test hosts.
//
// BuildersDemoTests.Full_flow starts it: the first stdin line is the config. After Release 1 it
// prints {"event":"release-published"} and waits for one line while the test seeds the records.
// The last stdout line is the summary.
import assert from "node:assert/strict";
import { createInterface } from "node:readline";
import { expect } from "playwright/test";
import { offlineReport, withOfflineBrowsers } from "./offline-browser.mjs";

const stdin = createInterface({ input: process.stdin })[Symbol.asyncIterator]();
const config = JSON.parse((await stdin.next()).value);
const { application } = config;
const platform = new URL(config.designUrl).origin;
const runtime = new URL(config.runtimeUrl).origin;
const keycloak = new URL(config.keycloakUrl).origin;
const design = `/api/design/applications/${application.slug}`;

const summary = {};
const offline = offlineReport();
const requests = [];

const columns = [
  { field: "amount", header: "Amount" },
  { field: "reason", header: "Reason" },
  { field: "status", header: "Status" },
];
const pending = [{ field: "status", op: "eq", value: "pending" }];

const step = (name) => console.error(`step: ${name}`);

async function signIn(page, loginUrl, username, password, landing) {
  await page.goto(loginUrl);
  await page.locator("#username").fill(username);
  await page.locator("#password").fill(password);
  await page.locator("#kc-login").click();
  await page.waitForURL(landing);
}

// What a Studio screen does on Save, for the kinds that have no screen.
async function saveWithFetch(page, kind, key, content) {
  const result = await page.evaluate(async ({ url, content }) => {
    const { token } = await (await fetch("/bff/csrf")).json();
    const response = await fetch(url, {
      method: "PUT",
      headers: { "Content-Type": "application/json", "X-CSRF-Token": token },
      body: JSON.stringify({ content: JSON.stringify(content), expectedRevision: 0 }),
    });
    return { status: response.status, body: await response.text() };
  }, { url: `${design}/definitions/${kind}/${key}`, content });
  assert.equal(result.status, 200, `${kind} ${key}: ${result.body}`);
}

async function newDefinition(page, kindLabel, key) {
  await page.goto(`${platform}/studio/${application.slug}`);
  const form = page.getByRole("form", { name: "New Definition" });
  await form.getByRole("combobox", { name: "Kind", exact: true }).selectOption({ label: kindLabel });
  if (key) await form.getByLabel("Key", { exact: true }).fill(key);
  await form.getByRole("button", { name: "Create", exact: true }).click();
}

async function saveDraft(page) {
  await page.getByRole("button", { name: "Save Draft", exact: true }).click();
  await expect(page.getByText("Draft saved.", { exact: true }).first()).toBeVisible();
}

async function addField(page, index, { name, type, required, ...bounds }) {
  await page.getByRole("button", { name: "Add field", exact: true }).click();
  await page.getByLabel(`Field ${index + 1} name`, { exact: true }).fill(name);
  await page.getByLabel(`Field ${index + 1} type`, { exact: true }).selectOption(type);
  if (required) await page.getByLabel(`Field ${index + 1} required`, { exact: true }).check();
  for (const [bound, value] of Object.entries(bounds))
    await page.getByLabel(`Field ${index + 1} ${bound}`, { exact: true }).fill(String(value));
}

async function buildRole(page, role, fields) {
  await newDefinition(page, "Roles and permissions", role);
  await page.getByRole("button", { name: "PurchaseRequest Read", exact: true }).click();
  const expand = page.getByRole("button", { name: /Fields \(3\)/ });
  if (await expand.getAttribute("aria-expanded") !== "true") await expand.click();
  for (const field of fields) {
    const chip = page.getByRole("button", { name: `PurchaseRequest.${field} Read`, exact: true });
    await chip.click();
    await expect(chip).toHaveAttribute("aria-pressed", "true");
  }
  await saveDraft(page);
}

const nextFrame = (page) => page.evaluate(() => new Promise((resolve) =>
  requestAnimationFrame(() => requestAnimationFrame(resolve))));

// Drags one palette item under the last component, as a Creator does with the mouse.
async function dropComponent(page, component) {
  const placed = page.locator("[data-puck-dropzone] .egx-page-component");
  const before = await placed.count();
  await expect(async () => {
    if (await placed.count() === before) {
      const item = page.getByTestId(`drawer-item:${component}`);
      await item.scrollIntoViewIfNeeded();
      const from = await item.boundingBox();
      const zone = await page.locator("[data-puck-dropzone]").first().boundingBox();
      const start = { x: from.x + from.width / 2, y: from.y + from.height / 2 };
      const end = { x: zone.x + zone.width / 2, y: zone.y + zone.height - 8 };
      await page.mouse.move(start.x, start.y);
      await page.mouse.down();
      for (let part = 1; part <= 15; part++) {
        await page.mouse.move(start.x + (end.x - start.x) * part / 15, start.y + (end.y - start.y) * part / 15);
        await nextFrame(page);
      }
      await page.mouse.up();
    }
    await expect(placed).toHaveCount(before + 1, { timeout: 2_000 });
  }).toPass({ timeout: 20_000 });
}

// Fills the properties of the component just dropped, which is selected; lists are typed as JSON.
async function addComponent(page, component, props) {
  await dropComponent(page, component);
  await expect(page.locator(`[data-puck-dropzone] [data-component="${component}"]`))
    .toHaveAttribute("data-selected", "true");
  const panel = page.getByTestId("page-properties");
  for (const [label, value] of Object.entries(props)) {
    const field = panel.getByLabel(label, { exact: true });
    await expect(field).toBeVisible();
    if (await field.evaluate((element) => element.tagName) === "SELECT") await field.selectOption(String(value));
    else await field.fill(Array.isArray(value) ? JSON.stringify(value) : String(value));
  }
}

async function openPageEditor(page, key, roles) {
  await newDefinition(page, "Page", key);
  // A new Page is open to nobody until the Creator chooses its roles.
  const warning = page.getByText("No role is chosen. After Publish, nobody can open this Page.", { exact: true });
  await expect(warning).toBeVisible();
  const choice = page.getByRole("group", { name: "Who can open this Page", exact: true });
  for (const role of roles) await choice.getByRole("checkbox", { name: role, exact: true }).check();
  await expect(warning).toHaveCount(0);
  await expect(choice.getByRole("checkbox", { checked: true })).toHaveCount(roles.length);
}

async function publish(page, release) {
  await page.goto(`${platform}/review?application=${application.slug}`);
  await page.getByRole("button", { name: "Publish", exact: true }).click();
  await expect(page.getByText(/^(Release \d+ published\.|Publish failed)$/)).toHaveText(
    `Release ${release} published.`, { timeout: 60_000 });
}

async function switchLanguage(page, name, dir) {
  await page.getByRole("button", { name: /^(Language|اللغة):/ }).click();
  await page.getByRole("menuitemradio", { name }).click();
  await expect(page.locator("html")).toHaveAttribute("dir", dir);
}

// The Grid's data columns: the last one holds the row actions.
async function gridColumns(page) {
  const headers = await page.locator("table thead th").allInnerTexts();
  return headers.slice(0, -1).map((header) => header.replace(/[▲▼]/g, "").trim().toLowerCase());
}

async function exportXlsx(page) {
  const [response, download] = await Promise.all([
    page.waitForResponse((candidate) => candidate.url().includes("/api/records/PurchaseRequest/export")),
    page.waitForEvent("download"),
    page.getByRole("button", { name: "XLSX", exact: true }).click(),
  ]);
  assert.equal(response.status(), 200);
  assert.equal(download.suggestedFilename(), "PurchaseRequest.xlsx");
  return (await response.body()).toString("base64");
}

async function build(page) {
  step("Studio shows the Application");
  await signIn(page, config.loginUrl, config.username, config.password, config.designUrl);
  await page.getByRole("link", { name: application.name }).first().click();

  step("Data Model");
  await newDefinition(page, "Data Model", "PurchaseRequest");
  await expect(page.getByLabel("Entity name", { exact: true })).toHaveValue("PurchaseRequest");
  await page.getByRole("combobox", { name: "Storage Mode", exact: true }).selectOption({ label: "Managed Table" });
  await addField(page, 0, { name: "amount", type: "number", required: true, min: 0 });
  await addField(page, 1, { name: "reason", type: "string", required: true, maxLength: 200 });
  await addField(page, 2, { name: "status", type: "string", required: true });
  await saveDraft(page);

  step("Roles");
  await buildRole(page, "operations", ["amount", "reason", "status"]);
  await buildRole(page, "viewer", ["amount", "reason"]);

  step("Theme");
  await newDefinition(page, "Theme");
  await page.getByLabel("Name in Arabic", { exact: true }).fill("EGX Arabic");
  await page.getByLabel("Name in English", { exact: true }).fill("EGX Arabic");
  await page.locator("#theme-primary").fill("#0b5d3b");
  await page.getByLabel("Font", { exact: true }).selectOption("Noto Sans Arabic");
  // The Theme editor shows no message after a save, so the answer itself is the proof.
  const [saved] = await Promise.all([
    page.waitForResponse((response) => response.request().method() === "PUT"
      && response.url().endsWith("/definitions/Theme/theme")),
    page.getByRole("button", { name: "Save Draft", exact: true }).click(),
  ]);
  assert.equal(saved.status(), 200);

  step("Reporting View and Report");
  await saveWithFetch(page, "ReportingView", "PurchaseRequestView",
    { entity: "PurchaseRequest", role: "operations", fields: ["amount", "reason", "status"] });
  await saveWithFetch(page, "Report", "PurchaseRequests",
    { title: "Purchase requests", view: "PurchaseRequestView", parameters: [], layout: config.reportLayout });

  step("Page landing");
  await openPageEditor(page, "landing", ["operations"]);
  await page.getByLabel("Arabic title", { exact: true }).fill("نظرة عامة على المشتريات");
  await page.getByLabel("English title", { exact: true }).fill("Purchase overview");
  await addComponent(page, "grid", {
    Entity: "PurchaseRequest", Columns: columns, Sort: [{ field: "amount", descending: true }],
    Filters: [{ field: "amount", op: "gte", value: 1000 }], pageSize: 50, Label: "Purchase requests",
  });
  await addComponent(page, "kpi", {
    Entity: "PurchaseRequest", Aggregate: "sum", "Value field": "amount", Filters: pending, Label: "Total amount",
  });
  await addComponent(page, "chart", {
    Entity: "PurchaseRequest", "Group by": "reason", "Value field": "amount", Aggregate: "sum",
    "Chart type": "bar", Filters: pending, Label: "Amount by reason",
  });
  await addComponent(page, "reportViewer", { Report: "PurchaseRequests" });
  await saveDraft(page);

  step("Page requests");
  await openPageEditor(page, "requests", ["operations", "viewer"]);
  await addComponent(page, "grid", {
    Entity: "PurchaseRequest", Columns: columns, Sort: [{ field: "amount", descending: true }],
    Label: "All purchase requests",
  });
  await saveDraft(page);

  step("Publish Release 1");
  await publish(page, 1);
}

async function useAsCreator(page) {
  step("Runtime in Arabic");
  await page.goto(`${runtime}/bff/login?returnUrl=${encodeURIComponent("/pages/landing")}`);
  await page.waitForURL(`${runtime}/pages/landing`);
  await page.getByRole("button", { name: /^(Language|اللغة):/ }).waitFor();
  await switchLanguage(page, /العربية/, "rtl");
  await expect(page.getByRole("link", { name: "نظرة عامة على المشتريات", exact: true })).toBeVisible();
  // A Page without a title is listed by its key.
  await expect(page.getByRole("link", { name: "requests", exact: true })).toBeVisible();
  const grid = page.getByRole("region", { name: "PurchaseRequest", exact: true });
  await expect(grid).toHaveAttribute("dir", "rtl");
  await expect(grid.locator("tbody tr")).toHaveCount(1);
  await expect(grid.locator("tbody")).toContainText("Disclosure request");
  await expect(page.getByText(/Office chairs|approved/)).toHaveCount(0);
  summary.page = { rtl: await page.locator("html").getAttribute("dir") === "rtl" };
  const primary = await page.evaluate(() => {
    for (const element of document.querySelectorAll("*"))
      if (getComputedStyle(element).getPropertyValue("--primary").trim().toLowerCase() === "#0b5d3b") return true;
    return false;
  });
  assert.equal(primary, true, "the Theme's primary colour must reach the Runtime");

  const kpi = page.getByRole("region", { name: "Total amount", exact: true });
  await expect(kpi.getByText(/^1,000$/)).toBeVisible();
  summary.dashboard = { total: Number((await kpi.getByText(/^1,000$/).innerText()).replace(/,/g, "")) };
  const chart = page.getByRole("region", { name: "Amount by reason", exact: true }).getByRole("img").first();
  await expect(chart).toHaveAttribute("aria-label", /Disclosure request/);
  assert.doesNotMatch(await chart.getAttribute("aria-label"), /Office chairs/);
  // The published Report opens on the Page, with or without Telerik.
  await expect(page.locator("#report-title")).toHaveText("Purchase requests");

  step("Runtime in English");
  await switchLanguage(page, /English/, "ltr");
  await expect(page.getByRole("link", { name: "Purchase overview", exact: true })).toBeVisible();
  await expect(grid).toHaveAttribute("dir", "ltr");
  await expect(grid.locator("tbody tr")).toHaveCount(1);
  assert.deepEqual(await gridColumns(page), ["amount", "reason", "status"]);
  summary.grid = { rows: await grid.locator("tbody tr").count(), export: await exportXlsx(page) };
  summary.grid.exportBytes = Buffer.from(summary.grid.export, "base64").length;

  step("Report");
  summary.report = { rendered: null };
  if (config.telerik) {
    await page.getByRole("button", { name: "Preview", exact: true }).click();
    await expect(page.locator(".trv-page-container")).toContainText("Disclosure request", { timeout: 60_000 });
    summary.report.rendered = true;
  }
}

async function useAsViewer(page) {
  step("Second user");
  const bodies = [];
  // Finished requests only: the body of a request the page cancelled never arrives.
  page.on("requestfinished", (request) => {
    const url = new URL(request.url());
    if (url.origin === runtime && /^\/(api|bff)\//.test(url.pathname) && !request.isNavigationRequest())
      bodies.push(request.response().then(async (response) => ({ url: url.href, body: await response.body() })));
  });
  await signIn(page, `${runtime}/bff/login?returnUrl=${encodeURIComponent("/pages/requests")}`,
    config.secondUsername, config.secondPassword, `${runtime}/pages/requests`);
  await page.getByRole("button", { name: /^(Language|اللغة):/ }).waitFor();
  await switchLanguage(page, /العربية/, "rtl");
  await switchLanguage(page, /English/, "ltr");
  const grid = page.getByRole("region", { name: "PurchaseRequest", exact: true });
  await expect(grid.locator("tbody tr")).toHaveCount(2);
  await expect(grid.locator("tbody")).toContainText("Disclosure request");
  await expect(grid.locator("tbody")).toContainText("Office chairs");
  const exported = await exportXlsx(page);

  // No grant on `landing`: neither the Page nor any of its components answers.
  const landing = await page.evaluate(async (ids) => Promise.all(["", ...ids.map((id) => `/components/${id}/data`)]
    .map(async (path) => (await fetch(`/api/runtime/pages/landing${path}`)).status)), summary.landingComponents);
  assert.equal(landing.length, 5);
  assert.ok(landing.every((status) => status === 404), `landing answered ${landing}`);
  const report = await page.evaluate(async () => (await fetch("/api/runtime/reports/PurchaseRequests?lang=en")).status);
  assert.equal(report, 404);

  const received = await Promise.all(bodies);
  assert.ok(received.some(({ url }) => url.includes("/api/records/PurchaseRequest?")), "the Grid's data was not logged");
  assert.ok(received.some(({ url }) => url.includes("/export?")), "the export was not logged");
  assert.ok(received.some(({ url }) => url.endsWith("/api/runtime/pages/requests")), "the Page was not logged");
  for (const { url, body } of received)
    assert.doesNotMatch(body.toString("utf8"), /status|pending|approved/i, `${url} names the hidden field`);

  summary.secondUser = {
    columns: await gridColumns(page),
    dir: await page.locator("html").getAttribute("dir"),
    export: exported,
  };

  // Asked on purpose and after the log above: this refusal names the field the caller sent.
  const refused = await page.evaluate(async () => {
    const response = await fetch("/api/records/PurchaseRequest?filter=status:eq:pending");
    return { status: response.status, body: await response.json() };
  });
  assert.equal(refused.status, 400);
  assert.equal(refused.body.error, "unreadable_field");
}

async function publishSecondRelease(page) {
  step("Release 2 adds notes");
  await newDefinition(page, "Data Model", "PurchaseRequest");
  await expect(page.getByLabel("Field 3 name", { exact: true })).toHaveValue("status");
  await addField(page, 3, { name: "notes", type: "string", required: false });
  await saveDraft(page);
  await publish(page, 2);
  await page.goto(`${runtime}/pages/landing`);
  await expect(page.getByRole("region", { name: "PurchaseRequest", exact: true }).locator("tbody"))
    .toContainText("Disclosure request");
}

await withOfflineBrowsers(platform, offline, 2, async ([creator, viewer]) => {
  for (const page of [creator, viewer]) {
    page.on("request", (request) => requests.push(request.url()));
    page.on("response", (response) => {
      if (response.status() >= 400) console.error(`HTTP ${response.status()}: ${response.url()}`);
    });
  }
  // Tall enough that the editor's palette and canvas never sit under the sticky header.
  await creator.setViewportSize({ width: 1440, height: 1800 });
  try {
    await build(creator);
    summary.landingComponents = await creator.evaluate(async (url) =>
      Object.keys(JSON.parse((await (await fetch(url)).json()).content).components),
    `${design}/definitions/Page/landing`);
    console.log(JSON.stringify({ event: "release-published" }));
    assert.equal((await stdin.next()).value, "seeded");
    await useAsCreator(creator);
    await useAsViewer(viewer);
    await publishSecondRelease(creator);
  } catch (error) {
    for (const [name, page] of [["creator", creator], ["viewer", viewer]]) {
      console.error(`${name} at ${page.url()}\n${(await page.locator("body").innerText().catch(() => "")).slice(0, 3000)}`);
      if (config.screenshots) await page.screenshot({ path: `${config.screenshots}/${name}.png`, fullPage: true }).catch(() => {});
    }
    throw error;
  }
}, {
  ignoreHTTPSErrors: true,
  bypass: [runtime, keycloak],
  args: ["--host-resolver-rules=MAP egx.test 127.0.0.1, MAP *.egx.test 127.0.0.1"],
});

assert.deepEqual(offline.externalRequests, []);
assert.deepEqual(offline.pageErrors, []);
const hosts = new Set([platform, runtime, keycloak]);
assert.deepEqual(requests.filter((url) => /^(https?|wss?):/.test(url) && !hosts.has(new URL(url).origin)), []);
assert.deepEqual(requests.filter((url) => /\/(packages|deploy)(\/|\?|$)/.test(url)), []);
summary.requests = requests.length;

console.log(JSON.stringify(summary));
process.exit(0);
