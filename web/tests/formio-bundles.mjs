// Issue #69: the real Studio and Runtime bundles. The Studio mounts the Form.io builder,
// the Runtime the renderer and never the builder (AC1); both work in Arabic RTL with every
// non-local request blocked (AC4); the Runtime's noeval kill switch holds and a publishable
// Form's validation still runs (AC2); a bound Form submits through Records and shows
// RFC 9457 errors on its fields (AC3). Served from `web/dist` by a local server, so this
// runs after `npm run build --prefix web`.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { extname, join, normalize } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { offlinePassed, offlineReport, withOfflineBrowser } from "./offline-browser.mjs";

const dist = fileURLToPath(new URL("../dist/", import.meta.url));
const contentTypes = {
  ".html": "text/html; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".woff": "font/woff",
  ".woff2": "font/woff2",
  ".svg": "image/svg+xml",
};

// The palette is the ADR-0017 subset; the Publish allowlist carries the same list.
const supportedTypes = [
  "attachment", "button", "checkbox", "columns", "datagrid", "datetime", "day", "email", "fieldset", "localisedText",
  "number", "panel", "radio", "select", "selectboxes", "textarea", "textfield",
];

async function withBundles(offline, run) {
  const server = createServer(async (request, response) => {
    const pathname = new URL(request.url, "http://local").pathname;
    const target = extname(pathname) ? pathname
      : pathname.startsWith("/studio/") ? "/studio.html" : "/runtime.html";
    const file = join(dist, normalize(target).replace(/^[/\\]+/, ""));
    try {
      const body = await readFile(file);
      response.writeHead(200, { "Content-Type": contentTypes[extname(file)] ?? "application/octet-stream" });
      response.end(body);
    } catch {
      response.writeHead(404).end();
    }
  });
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  try {
    const origin = `http://127.0.0.1:${server.address().port}`;
    return await withOfflineBrowser(origin, offline, (page) => run(page, origin));
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
}

// Every JS module the document loads, following static imports to the end of the graph.
async function jsGraph(entry) {
  const html = await readFile(join(dist, entry), "utf8");
  const pending = [...html.matchAll(/(?:src|href)="(\/assets\/[^"]+\.js)"/g)].map((match) => match[1]);
  const files = new Set();
  while (pending.length > 0) {
    const url = pending.pop();
    if (files.has(url)) continue;
    files.add(url);
    const source = await readFile(join(dist, url), "utf8");
    for (const match of source.matchAll(/["'](\.\/[^"']+\.js)["']/g)) {
      pending.push(new URL(match[1], `http://local${url}`).pathname);
    }
  }
  return files;
}

async function sources(entry) {
  const files = await jsGraph(entry);
  return Promise.all([...files].map((url) => readFile(join(dist, url), "utf8")));
}

test("the Runtime bundle renders the active Form offline and holds noeval", async () => {
  // A malicious schema that a crafted Draft could contain: Publish rejects it (AC2), but the
  // renderer must be safe on its own too. The probe components must never execute.
  const schema = {
    display: "form",
    entity: "Disclosure",
    components: [
      { type: "textfield", key: "name", label: "الاسم", input: true, validate: { required: true } },
      {
        type: "textfield", key: "probe", label: "probe", input: true,
        calculateValue: "window.__egxCanary = (window.__egxCanary || 0) + 1",
        customConditional: "window.__egxCanary = (window.__egxCanary || 0) + 10; show = true",
        validate: { custom: "window.__egxCanary = (window.__egxCanary || 0) + 100; valid = true" },
      },
      { type: "button", key: "submit", label: "إرسال", action: "submit" },
    ],
  };
  const offline = offlineReport();
  let posted;
  await withBundles(offline, async (page, origin) => {
    await page.route("**/bff/preferences", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ language: "ar" }),
    }));
    // #215: the Runtime shell asks for the session's groups on every page.
    await page.route("**/bff/user", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ groups: [] }),
    }));
    // #82: the Runtime header's bell fetches the signed-in user's notifications.
    await page.route("**/api/notifications**", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/outage-notices", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ notices: [] }),
    }));
    await page.route("**/api/runtime/context", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        applicationId: "5eed0000-0000-4000-8000-000000000001",
        slug: "hr",
        name: "HR",
        partnerMode: "internal",
      }),
    }));
    // #178: the Runtime Home asks for Entry Points first; none here, so it keeps #177's
    // default Form section below.
    await page.route("**/api/runtime/entry-points", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/forms/main", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ kind: "Form", key: "main", version: 1, content: JSON.stringify(schema) }),
    }));
    await page.route("**/api/runtime/pages", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/navigation", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ theme: null, menu: [], landingPage: null }),
    }));
    await page.route("**/bff/csrf", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ token: "test-token" }),
    }));
    await page.route("**/api/records/Disclosure", (route) => {
      posted = JSON.parse(route.request().postData() ?? "{}");
      return route.fulfill({
        status: 201,
        contentType: "application/json",
        body: JSON.stringify({ id: "11111111-1111-1111-1111-111111111111" }),
      });
    });
    await page.goto(`${origin}/runtime.html`);
    await page.locator(".egx-renderer input").first().waitFor();

    assert.equal(await page.locator("[ref='sidebar-component']").count(), 0, "Runtime has no builder palette");
    assert.equal(await page.locator(".component-settings-button-edit").count(), 0, "Runtime has no builder controls");

    const direction = await page.locator(".egx-renderer .form-control").first()
      .evaluate((input) => getComputedStyle(input).direction);
    assert.equal(direction, "rtl");
    assert.match(await page.locator(".egx-renderer label").first().innerText(), /الاسم/);

    // Required validation still fires (validation is not JavaScript evaluation)...
    await page.locator(".egx-renderer button[type='submit']").click();
    await page.locator(".egx-renderer .is-invalid").first().waitFor();
    assert.equal(await page.evaluate(() => window.__egxCanary ?? null), null, "noeval ran a canary");

    // ...and a valid submit posts the data through Records and reports the record id.
    await page.locator(".egx-renderer input").first().fill("Status");
    await page.locator(".egx-renderer button[type='submit']").click();
    await page.locator(".egx-renderer .alert-success").waitFor();
    assert.match(await page.locator(".egx-renderer .alert-success").innerText(),
      /11111111-1111-1111-1111-111111111111/);
    assert.deepEqual(posted, { name: "Status" });
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("the Runtime applies visibility, conditional required and calculations Rules", async () => {
  const schema = {
    display: "form",
    entity: "Disclosure",
    components: [
      { type: "textfield", key: "kind", label: "Kind", input: true },
      { type: "number", key: "amount", label: "Amount", input: true, validate: { required: true } },
      { type: "number", key: "total", label: "Total", input: true },
      { type: "button", key: "submit", label: "إرسال", action: "submit" },
    ],
    rules: [
      {
        key: "show-amount", kind: "visibility", target: "amount",
        expression: { op: "eq", args: [{ field: "kind" }, { lit: { t: "string", v: "senior" } }] },
        tests: [],
      },
      {
        key: "amount-required", kind: "required", target: "amount",
        expression: { op: "eq", args: [{ field: "kind" }, { lit: { t: "string", v: "senior" } }] },
        tests: [],
      },
      {
        key: "double-total", kind: "calculation", target: "total",
        expression: {
          op: "if",
          args: [
            { op: "is_null", args: [{ field: "amount" }] },
            { lit: { t: "decimal", v: "0" } },
            { op: "mul", args: [{ field: "amount" }, { lit: { t: "decimal", v: "2" } }] },
          ],
        },
        tests: [],
      },
    ],
  };
  const offline = offlineReport();
  const posted = [];
  await withBundles(offline, async (page, origin) => {
    await page.route("**/bff/preferences", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ language: "ar" }),
    }));
    // #215: the Runtime shell asks for the session's groups on every page.
    await page.route("**/bff/user", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ groups: [] }),
    }));
    // #82: the Runtime header's bell fetches the signed-in user's notifications.
    await page.route("**/api/notifications**", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/outage-notices", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ notices: [] }),
    }));
    await page.route("**/api/runtime/context", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        applicationId: "5eed0000-0000-4000-8000-000000000001",
        slug: "hr",
        name: "HR",
        partnerMode: "internal",
      }),
    }));
    // #178: the Runtime Home asks for Entry Points first; none here, so it keeps #177's
    // default Form section below.
    await page.route("**/api/runtime/entry-points", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/forms/main", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ kind: "Form", key: "main", version: 1, content: JSON.stringify(schema) }),
    }));
    await page.route("**/api/runtime/pages", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/navigation", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ theme: null, menu: [], landingPage: null }),
    }));
    await page.route("**/bff/csrf", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ token: "test-token" }),
    }));
    await page.route("**/api/records/Disclosure", (route) => {
      posted.push(JSON.parse(route.request().postData() ?? "{}"));
      return route.fulfill({
        status: 201,
        contentType: "application/json",
        body: JSON.stringify({ id: "22222222-2222-2222-2222-222222222222" }),
      });
    });
    await page.goto(`${origin}/runtime.html`);
    await page.locator(".formio-component-amount.formio-hidden").waitFor({ state: "attached" });

    // Rule-hidden on load; the Rule is server-side too, so the value is never trusted.
    assert.equal(await page.locator(".formio-component-amount").isVisible(), false);

    // Conditional required fires only once the visibility Rule shows the field.
    const submitAndPost = async () => {
      const response = page.waitForResponse(
        (candidate) => candidate.url().includes("/api/records/Disclosure")
          && candidate.request().method() === "POST",
      );
      await page.locator(".egx-renderer button[type='submit']").click();
      await response;
    };

    // The component is statically required, but a Rule hides it; Form.io skips hidden
    // validation, so the submission goes through without amount.
    await submitAndPost();
    assert.equal(posted.length, 1);
    assert.notEqual(posted[0].amount, 5);

    await page.locator(".formio-component-kind input").fill("senior");
    await page.locator(".formio-component-amount").waitFor({ state: "visible" });
    await page.locator(".egx-renderer button[type='submit']").click();
    await page.locator(".formio-component-amount .is-invalid").waitFor();

    await page.locator(".formio-component-amount input").fill("5");
    await page.waitForFunction(() => {
      const input = document.querySelector(".formio-component-total input");
      return input && input.value === "10";
    });
    await submitAndPost();
    assert.equal(posted.length, 2);
    assert.deepEqual(posted[1], { kind: "senior", amount: 5, total: 10 });

    // Hiding clears the value and the submitted payload; total is recomputed as 0.
    await page.locator(".formio-component-kind input").fill("clerk");
    await page.locator(".formio-component-amount.formio-hidden").waitFor({ state: "attached" });
    await submitAndPost();
    assert.equal(posted.length, 3);
    assert.notEqual(posted[2].amount, 5);
    assert.equal(posted[2].total, 0);
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("the Runtime shows RFC 9457 field errors from Records", async () => {
  const schema = {
    display: "form",
    entity: "Disclosure",
    components: [
      { type: "textfield", key: "name", label: "الاسم", input: true },
      { type: "button", key: "submit", label: "إرسال", action: "submit" },
    ],
  };
  const offline = offlineReport();
  await withBundles(offline, async (page, origin) => {
    await page.route("**/bff/preferences", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ language: "ar" }),
    }));
    // #215: the Runtime shell asks for the session's groups on every page.
    await page.route("**/bff/user", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ groups: [] }),
    }));
    // #82: the Runtime header's bell fetches the signed-in user's notifications.
    await page.route("**/api/notifications**", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/outage-notices", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ notices: [] }),
    }));
    await page.route("**/api/runtime/context", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({
        applicationId: "5eed0000-0000-4000-8000-000000000001",
        slug: "hr",
        name: "HR",
        partnerMode: "internal",
      }),
    }));
    // #178: the Runtime Home asks for Entry Points first; none here, so it keeps #177's
    // default Form section below.
    await page.route("**/api/runtime/entry-points", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/forms/main", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ kind: "Form", key: "main", version: 1, content: JSON.stringify(schema) }),
    }));
    await page.route("**/api/runtime/pages", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ items: [] }),
    }));
    await page.route("**/api/runtime/navigation", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ theme: null, menu: [], landingPage: null }),
    }));
    await page.route("**/bff/csrf", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ token: "test-token" }),
    }));
    await page.route("**/api/records/Disclosure", (route) => route.fulfill({
      status: 400,
      contentType: "application/problem+json",
      body: JSON.stringify({
        type: "https://tools.ietf.org/html/rfc9457",
        title: "One or more validation errors occurred.",
        status: 400,
        errors: { name: ["Must be at most 3 characters."] },
      }),
    }));
    await page.goto(`${origin}/runtime.html`);
    await page.locator(".egx-renderer input").first().waitFor();
    await page.locator(".egx-renderer input").first().fill("Too long");
    await page.locator(".egx-renderer button[type='submit']").click();
    await page.locator(".egx-renderer .alert-danger").waitFor();
    await page.locator(".egx-renderer [data-component-key='name']").waitFor();
    assert.match(await page.locator(".egx-renderer").innerText(), /Must be at most 3 characters\./);
  });
  // The deliberate 400 is the point of this test: assert no external traffic or page errors.
  assert.deepEqual(offline.externalRequests, []);
  assert.deepEqual(offline.pageErrors, []);
});

const gridSchema = {
  display: "form",
  entity: "Invoice",
  components: [
    {
      type: "datagrid", key: "lines", label: "Lines", initEmpty: true, reorder: true,
      validate: { minLength: 0, maxLength: 5 },
      components: [
        { type: "textfield", key: "sku", label: "SKU", validate: { required: true } },
        { type: "number", key: "amount", label: "Amount" },
        { type: "day", key: "due", label: "Due" },
      ],
    },
    { type: "button", key: "submit", label: "Submit", action: "submit" },
  ],
};

const gridRowOne = "a1f4a4a4-1111-4444-8444-000000000001";
const gridRowTwo = "a1f4a4a4-1111-4444-8444-000000000002";

async function routeTaskPage(page, { language, writableFields, record, onPost,
  formSchema = gridSchema, taskId = "5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f",
  recordId = "6f1c2a44-3b7e-4b0e-9a2f-1f7f2f0c9d11", entity = "Invoice" }) {
  const applicationId = "5eed0000-0000-4000-8000-000000000001";
  await page.route("**/bff/preferences", (route) => route.fulfill({
    status: 200, contentType: "application/json", body: JSON.stringify({ language }),
  }));
  await page.route("**/bff/user", (route) => route.fulfill({
    status: 200, contentType: "application/json", body: JSON.stringify({ groups: [] }),
  }));
  await page.route("**/api/notifications**", (route) => route.fulfill({
    status: 200, contentType: "application/json", body: JSON.stringify({ items: [] }),
  }));
  await page.route("**/api/runtime/outage-notices", (route) => route.fulfill({
    status: 200, contentType: "application/json", body: JSON.stringify({ notices: [] }),
  }));
  await page.route("**/api/runtime/context", (route) => route.fulfill({
    status: 200, contentType: "application/json",
    body: JSON.stringify({ applicationId, slug: "hr", name: "HR", partnerMode: "internal" }),
  }));
  await page.route("**/api/runtime/navigation", (route) => route.fulfill({
    status: 200, contentType: "application/json",
    body: JSON.stringify({ theme: null, menu: [], landingPage: null }),
  }));
  await page.route("**/bff/csrf", (route) => route.fulfill({
    status: 200, contentType: "application/json", body: JSON.stringify({ token: "test-token" }),
  }));
  await page.route(`**/api/tasks/${taskId}**`, (route) => {
    if (route.request().method() === "POST") {
      onPost(JSON.parse(route.request().postData() ?? "{}"));
      return route.fulfill({
        status: 200, contentType: "application/json",
        body: JSON.stringify({ id: taskId, revision: 2, outcome: "Accept", state: "Completed", processing: false }),
      });
    }
    return route.fulfill({
      status: 200, contentType: "application/json",
      body: JSON.stringify({
        task: {
          id: taskId, applicationId, name: "Review invoice", revision: 1, state: "Claimed",
          formKey: "invoice.review", formVersion: 1, recordId, allowedOutcomes: ["Accept"],
        },
        formSchema,
        record: { id: recordId, entity, revision: 1, dataModelVersion: 1, data: record },
        allowedOutcomes: ["Accept"],
        writableFields,
        processing: false,
      }),
    });
  });
  return { taskId, applicationId };
}

test("the Runtime renders a Data Grid with keyboard movement and round-trips _rowId", async () => {
  const offline = offlineReport();
  let sent;
  await withBundles(offline, async (page, origin) => {
    const record = {
      lines: [
        { _rowId: gridRowOne, sku: "A", amount: 10, due: "2026-12-14" },
        { _rowId: gridRowTwo, sku: "B", amount: 20, due: "2026-12-15" },
      ],
    };
    const { taskId } = await routeTaskPage(page, {
      language: "en",
      writableFields: ["lines", "lines.sku", "lines.amount", "lines.due"],
      record,
      onPost: (body) => { sent = body; },
    });
    await page.goto(`${origin}/tasks/${taskId}`);
    await page.locator(".egx-renderer table.datagrid-table").waitFor();

    const headers = await page.locator(".egx-renderer thead th").evaluateAll((cells) =>
      cells.map((cell) => ({ scope: cell.getAttribute("scope"), text: cell.textContent.trim() })));
    assert.ok(headers.length >= 4);
    assert.ok(headers.every((header) => header.scope === "col"), JSON.stringify(headers));
    assert.match(headers[1].text, /SKU/);

    assert.equal(await page.getByLabel("SKU, row 1").inputValue(), "A");
    assert.equal(await page.getByLabel("Amount, row 2").inputValue(), "20");
    assert.equal(await page.getByLabel("Due Month, row 1").inputValue(), "12");
    assert.equal(await page.getByRole("button", { name: "Add row 3" }).count(), 1);
    assert.equal(await page.getByRole("button", { name: "Remove row 2" }).count(), 1);

    await page.getByRole("button", { name: "Move row 2 up" }).click();
    await page.waitForFunction(() =>
      document.querySelector('.egx-renderer input[aria-label="SKU, row 1"]')?.value === "B");
    assert.equal(await page.getByLabel("SKU, row 2").inputValue(), "A");
    assert.equal(await page.getByLabel("SKU, row 1").evaluate((input) => input === document.activeElement), true);

    await page.getByRole("button", { name: "Add row 3" }).click();
    await page.getByLabel("SKU, row 3").waitFor();
    await page.getByRole("button", { name: "Remove row 3" }).click();
    await page.waitForFunction(() => document.querySelectorAll(".egx-renderer tbody tr").length === 2);
    await page.getByRole("button", { name: "Add row 3" }).click();
    await page.getByLabel("SKU, row 3").waitFor();

    const completed = page.waitForResponse((response) =>
      response.url().includes(`/api/tasks/${taskId}`) && response.request().method() === "POST");
    await page.getByRole("button", { name: "Accept" }).click();
    await completed;
    assert.ok(sent, "the completion posted the grid data");
    assert.deepEqual(sent.data.lines.map((row) => row._rowId ?? null), [gridRowTwo, gridRowOne, null]);
    assert.deepEqual(sent.data.lines.map((row) => row.sku), ["B", "A", ""]);
    assert.equal(sent.data.lines[0].due, "12/15/2026");
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("the Runtime maps a per-row RFC 9457 error to the right cell in ar and en", async () => {
  const offline = offlineReport();
  let language = "en";
  let posted;
  await withBundles(offline, async (page, origin) => {
    const schema = {
      display: "form",
      entity: "Invoice",
      components: [
        {
          type: "datagrid", key: "lines", label: "Lines", initEmpty: true, reorder: true,
          validate: { minLength: 0, maxLength: 5 },
          components: [
            { type: "textfield", key: "sku", label: "SKU", validate: { required: true } },
            { type: "number", key: "amount", label: "Amount", validate: { required: true } },
          ],
        },
        { type: "button", key: "submit", label: "Submit", action: "submit" },
      ],
    };
    const json = (body, status = 200) => ({
      status, contentType: status === 200 ? "application/json" : "application/problem+json",
      body: JSON.stringify(body),
    });
    await page.route("**/bff/preferences", (route) => route.fulfill(json({ language })));
    await page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
    await page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
    await page.route("**/api/runtime/context", (route) => route.fulfill(json({
      applicationId: "5eed0000-0000-4000-8000-000000000001",
      slug: "hr", name: "HR", partnerMode: "internal",
    })));
    await page.route("**/api/runtime/entry-points", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/forms/main", (route) => route.fulfill(json({
      kind: "Form", key: "main", version: 1, content: JSON.stringify(schema),
    })));
    await page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/navigation", (route) => route.fulfill(json({
      theme: null, menu: [], landingPage: null,
    })));
    await page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
    await page.route("**/api/records/Invoice", (route) => {
      posted = JSON.parse(route.request().postData() ?? "{}");
      return route.fulfill(json({
        type: "https://tools.ietf.org/html/rfc9457",
        title: "One or more validation errors occurred.",
        status: 400,
        errors: { "lines[1].amount": ["Must be at most 10."] },
      }, 400));
    });

    for (const locale of ["ar", "en"]) {
      language = locale;
      await page.goto(`${origin}/runtime.html`);
      await page.locator(".egx-renderer button.formio-button-add-row").waitFor();
      await page.locator(".egx-renderer button.formio-button-add-row").click();
      await page.waitForFunction(() => document.querySelectorAll(".egx-renderer tbody tr").length === 1);
      await page.locator(".egx-renderer button.formio-button-add-row").click();
      await page.waitForFunction(() => document.querySelectorAll(".egx-renderer tbody tr").length === 2);
      for (const row of [0, 1]) {
        await page.locator(`.egx-renderer input[name="data[lines][${row}][sku]"]`).fill(`S${row + 1}`);
        await page.locator(`.egx-renderer input[name="data[lines][${row}][amount]"]`).fill(String(row === 0 ? 5 : 20));
      }
      await page.locator(".egx-renderer button[type='submit']").click();
      await page.locator(".egx-renderer .alert-danger").waitFor();
      const alert = await page.locator(".egx-renderer .alert-danger").innerText();
      assert.match(alert, /Must be at most 10\./);
      const rows = page.locator(".egx-renderer tbody tr");
      const firstAmount = await rows.nth(0).locator(".formio-component-amount").innerText();
      const secondAmount = await rows.nth(1).locator(".formio-component-amount").innerText();
      assert.doesNotMatch(firstAmount, /Must be at most 10\./);
      assert.match(secondAmount, /Must be at most 10\./);
      assert.ok(posted?.lines?.length === 2);
    }
  });
  assert.deepEqual(offline.pageErrors, []);
});

test("a read-only Data Grid exposes no row controls", async () => {
  const offline = offlineReport();
  await withBundles(offline, async (page, origin) => {
    const { taskId } = await routeTaskPage(page, {
      language: "en",
      writableFields: [],
      record: { lines: [{ _rowId: gridRowOne, sku: "A", amount: 10, due: "2026-12-14" }] },
      onPost: () => {},
    });
    await page.goto(`${origin}/tasks/${taskId}`);
    await page.locator(".egx-renderer table.datagrid-table").waitFor();
    assert.equal(await page.locator(".egx-renderer button.formio-button-add-row").count(), 0);
    assert.equal(await page.locator(".egx-renderer button.formio-button-remove-row").count(), 0);
    assert.equal(await page.locator(".egx-renderer button[data-egx-move]").count(), 0);
    assert.equal(await page.locator(".egx-renderer th[data-egx-row-actions]").count(), 0);
    assert.equal(await page.getByLabel("SKU, row 1").isDisabled(), true);
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("the Runtime renders Stars in ar and en as a numeric native radio group", async () => {
  const offline = offlineReport();
  const posted = [];
  await withBundles(offline, async (page, origin) => {
    let language = "en";
    const json = (body, status = 200) => ({
      status,
      contentType: status === 200 ? "application/json" : "application/problem+json",
      body: JSON.stringify(body),
    });
    await page.route("**/bff/preferences", (route) => route.fulfill(json({ language })));
    await page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
    await page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
    await page.route("**/api/runtime/context", (route) => route.fulfill(json({
      applicationId: "5eed0000-0000-4000-8000-000000000001",
      slug: "hr", name: "HR", partnerMode: "internal",
    })));
    await page.route("**/api/runtime/entry-points", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/forms/main", (route) => {
      const label = language === "ar" ? "التقييم" : "Rating";
      const schema = {
        display: "form",
        entity: "Review",
        components: [
          { type: "stars", key: "rating", label },
          { type: "button", key: "submit", label: language === "ar" ? "إرسال" : "Submit", action: "submit" },
        ],
      };
      return route.fulfill(json({
        kind: "Form", key: "main", version: 1, content: JSON.stringify(schema),
      }));
    });
    await page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/navigation", (route) => route.fulfill(json({
      theme: null, menu: [], landingPage: null,
    })));
    await page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
    await page.route("**/api/records/Review", (route) => {
      posted.push({ language, body: JSON.parse(route.request().postData() ?? "{}") });
      return route.fulfill(json({ id: "11111111-1111-1111-1111-111111111111" }, 201));
    });

    for (const locale of ["ar", "en"]) {
      language = locale;
      await page.goto(`${origin}/runtime.html`);
      await page.locator("fieldset.egx-stars").waitFor();
      assert.equal(await page.locator("fieldset.egx-stars input[type='radio']").count(), 6);
      assert.equal(await page.locator("fieldset.egx-stars legend").innerText(),
        locale === "ar" ? "التقييم" : "Rating");
      assert.equal(await page.locator("label[for='rating-3']").innerText(),
        locale === "ar" ? "3 من 5" : "3 of 5");
      assert.equal(await page.locator("label[for='rating-none']").innerText(),
        locale === "ar" ? "بدون تقييم" : "No rating");

      const first = await page.locator(".egx-star-option").nth(0).boundingBox();
      const second = await page.locator(".egx-star-option").nth(1).boundingBox();
      if (locale === "ar") assert.ok(first.x > second.x, "Arabic stars run right to left");
      else assert.ok(first.x < second.x, "English stars run left to right");

      await page.getByLabel(locale === "ar" ? "4 من 5" : "4 of 5").check();
      const response = page.waitForResponse((candidate) =>
        candidate.url().includes("/api/records/Review") && candidate.request().method() === "POST");
      await page.locator(".egx-renderer button[type='submit']").click();
      await response;
      const last = posted.at(-1);
      assert.equal(last.language, locale);
      assert.deepEqual(last.body, { rating: 4 });
      assert.equal(typeof last.body.rating, "number");
    }
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("a required Stars field announces that it is missing and then answered", async () => {
  const offline = offlineReport();
  await withBundles(offline, async (page, origin) => {
    const json = (body) => ({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    await page.route("**/bff/preferences", (route) => route.fulfill(json({ language: "en" })));
    await page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
    await page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
    await page.route("**/api/runtime/context", (route) => route.fulfill(json({
      applicationId: "5eed0000-0000-4000-8000-000000000001", slug: "hr", name: "HR", partnerMode: "internal",
    })));
    await page.route("**/api/runtime/entry-points", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
    await page.route("**/api/runtime/navigation", (route) => route.fulfill(json({
      theme: null, menu: [], landingPage: null,
    })));
    await page.route("**/api/runtime/forms/main", (route) => route.fulfill(json({
      kind: "Form", key: "main", version: 1, content: JSON.stringify({
        display: "form",
        entity: "Review",
        components: [
          { type: "stars", key: "rating", label: "Rating", validate: { required: true } },
          { type: "button", key: "submit", label: "Submit", action: "submit" },
        ],
      }),
    })));
    await page.goto(`${origin}/runtime.html`);
    const group = page.getByRole("radiogroup", { name: "Rating" });
    await group.waitFor();
    assert.equal(await group.getAttribute("aria-required"), "true");
    await page.locator(".egx-renderer button[type='submit']").click();
    await page.locator("fieldset.egx-stars[aria-invalid='true']").waitFor();
    await page.locator(".formio-component-rating .formio-errors", { hasText: "Rating is required" }).waitFor();
    await group.getByLabel("3 of 5").check();
    await page.locator("fieldset.egx-stars[aria-invalid='false']").waitFor();
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("a Stars task disables read-only controls and clearing sends null", async () => {
  const offline = offlineReport();
  await withBundles(offline, async (page, origin) => {
    const starsSchema = {
      display: "form",
      entity: "Review",
      components: [{ type: "stars", key: "rating", label: "Rating" }],
    };
    let posted;
    const writable = await routeTaskPage(page, {
      language: "en",
      writableFields: ["rating"],
      record: { rating: 4 },
      formSchema: starsSchema,
      entity: "Review",
      taskId: "5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e70",
      recordId: "6f1c2a44-3b7e-4b0e-9a2f-1f7f2f0c9d12",
      onPost: (body) => { posted = body; },
    });
    await page.goto(`${origin}/tasks/${writable.taskId}`);
    await page.locator("fieldset.egx-stars").waitFor();
    assert.equal(await page.getByLabel("4 of 5").isChecked(), true);

    await page.getByLabel("No rating").check();
    const completed = page.waitForResponse((response) =>
      response.url().includes(`/api/tasks/${writable.taskId}`) && response.request().method() === "POST");
    await page.getByRole("button", { name: "Accept" }).click();
    await completed;
    assert.ok(posted?.data, "the completion posted the task data");
    assert.equal(Object.hasOwn(posted.data, "rating"), true, "clearing a stored rating keeps the key");
    assert.equal(posted.data.rating, null);

    const readOnly = await routeTaskPage(page, {
      language: "en",
      writableFields: [],
      record: { rating: 4 },
      formSchema: starsSchema,
      entity: "Review",
      taskId: "5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e71",
      recordId: "6f1c2a44-3b7e-4b0e-9a2f-1f7f2f0c9d13",
      onPost: () => {},
    });
    await page.goto(`${origin}/tasks/${readOnly.taskId}`);
    await page.locator("fieldset.egx-stars").waitFor();
    const disabled = await page.locator("fieldset.egx-stars input[type='radio']")
      .evaluateAll((inputs) => inputs.every((input) => input.disabled));
    assert.equal(disabled, true, "every stars control is disabled for a read-only field");
    assert.equal(await page.getByLabel("4 of 5").isChecked(), true);
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("the Studio bundle offers the supported palette, locked down, offline", async () => {
  const seed = {
    display: "form",
    components: [{ type: "textfield", key: "name", label: "الاسم", input: true }],
  };
  const offline = offlineReport();
  let saved;
  await withBundles(offline, async (page, origin) => {
    await page.route("**/bff/preferences", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ language: "en" }),
    }));
    const savedBody = new Promise((resolve) => {
      void page.route("**/api/design/applications/demo/definitions/Form/main", async (route) => {
        if (route.request().method() === "PUT") {
          saved = JSON.parse(route.request().postData() ?? "{}");
          await route.fulfill({
            status: 200,
            contentType: "application/json",
            body: JSON.stringify({ revision: 2 }),
          });
          resolve(saved);
          return;
        }
        await route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ content: JSON.stringify(seed), revision: 1, canEdit: true }),
        });
      });
    });
    await page.route("**/api/design/applications", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ applications: [
        { id: "5eed0000-0000-4000-8000-000000000001", slug: "demo", name: "Demo", roles: ["creator"] },
      ] }),
    }));
    await page.route("**/api/design/applications/demo/definitions", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ definitions: [
        { kind: "Form", key: "main", draftRevision: 1, activeVersion: null, differsFromActive: false },
      ] }),
    }));
    await page.route(/\/api\/design\/applications\/demo\/plugins\?kind=FormComponent$/, (route) =>
      route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ keys: [] }),
      }));
    await page.route("**/bff/csrf", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ token: "test-token" }),
    }));
    // #358: the Studio reads the platform domain and Elsa Studio's port from the BFF user call.
    await page.route("**/bff/user", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ platformDomain: "egx.test", elsaStudioPort: 5237 }),
    }));
    await page.goto(`${origin}/studio.html?application=demo`);
    await page.getByRole("link", { name: "Form · main" }).click();
    await page.locator(".component-settings-button-edit").first().waitFor({ state: "attached" });

    const offered = await page.locator(".egx-builder [ref='sidebar-component'][data-type]")
      .evaluateAll((elements) => elements.map((element) => element.dataset.type).sort());
    assert.deepEqual(offered, supportedTypes);
    assert.match(
      await page.locator(".egx-builder [ref='sidebar-component'][data-type='datagrid']").innerText(),
      /Data Grid/,
    );

    // The edit modal offers no JavaScript, logic, conditional or calculated-value controls.
    await page.locator(".component-settings-button-edit").first().dispatchEvent("click");
    await page.locator(".component-edit-container").waitFor({ state: "visible" });
    const settings = await page.locator(".component-edit-container").innerText();
    for (const title of ["Logic", "Custom Validation", "JSONLogic Validation", "Calculated Value", "Conditional"])
      assert.equal(settings.includes(title), false, `settings still offer ${title}`);
    await page.locator(".component-edit-container [ref='cancelButton']").click();
    await page.locator(".component-edit-container").waitFor({ state: "detached" });

    // Drag a Text Area in, save the Draft, and check the payload.
    await page.locator("[ref='sidebar-component'][data-type='textarea']")
      .dragTo(page.locator(".egx-builder .formio-component-name").first(), { targetPosition: { x: 20, y: 8 } });
    await page.locator(".component-edit-container [ref='saveButton']").click();
    await page.locator(".egx-builder .formio-component-textarea").waitFor();
    await page.getByLabel("Entity").fill("Disclosure");

    // The visual Rule editor writes the typed JSON at the schema root (AC1).
    await page.getByRole("button", { name: "Add Rule" }).click();
    await page.getByRole("region", { name: /Rule/ }).first().waitFor();
    await page.getByRole("button", { name: "Save Draft" }).click();
    await savedBody;

    assert.ok(saved?.content, "the Studio PUT a Draft");
    const form = JSON.parse(saved.content);
    assert.equal(form.entity, "Disclosure");
    assert.ok(form.components.some((component) => component.type === "textarea"), "the new component was saved");
    assert.equal(form.rules.length, 1, "the Rule editor wrote the Rule set");
    assert.equal(form.rules[0].kind, "visibility");
    assert.equal(typeof form.rules[0].expression, "object");
    assert.equal(form.rules[0].tests.length, 1, "each Rule carries a test case");
    // Form.io writes empty defaults back; only a non-empty feature is a failure.
    const featureKeys = ["calculateValue", "customDefaultValue", "customConditional", "logic", "conditional", "custom", "json"];
    const empty = (value) => value === null || value === "" || value === false
      || (Array.isArray(value) && value.every(empty))
      || (typeof value === "object" && Object.values(value).every(empty));
    const offenders = [];
    const walk = (node, path) => {
      if (Array.isArray(node)) return node.forEach((item, index) => walk(item, `${path}[${index}]`));
      if (typeof node !== "object" || node === null) return;
      for (const [key, value] of Object.entries(node)) {
        if (featureKeys.includes(key) && !empty(value)) offenders.push(`${path}.${key}=${JSON.stringify(value)}`);
        walk(value, `${path}.${key}`);
      }
    };
    walk(form, "form");
    assert.deepEqual(offenders, []);
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("Form_component_bundles", { timeout: 60_000 }, async () => {
  const seed = {
    display: "form",
    components: [{ type: "textfield", key: "name", label: "Name", input: true }],
  };
  const offline = offlineReport();
  await withBundles(offline, async (page, origin) => {
    let releasePlugins;
    const pluginGate = new Promise((resolve) => { releasePlugins = resolve; });
    let markPluginRequested;
    const pluginRequested = new Promise((resolve) => { markPluginRequested = resolve; });

    await page.route("**/bff/preferences", (route) => {
      if (route.request().method() === "PUT") return route.fulfill({ status: 204 });
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ language: "en" }),
      });
    });
    await page.route("**/api/design/applications", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ applications: [
        { id: "5eed0000-0000-4000-8000-000000000001", slug: "demo", name: "Demo", roles: ["creator"] },
      ] }),
    }));
    await page.route("**/api/design/applications/demo/definitions", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ definitions: [
        { kind: "Form", key: "main", draftRevision: 1, activeVersion: null, differsFromActive: false },
      ] }),
    }));
    await page.route("**/api/design/applications/demo/definitions/Form/main", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ content: JSON.stringify(seed), revision: 1, canEdit: true }),
    }));
    await page.route(/\/api\/design\/applications\/demo\/plugins\?kind=FormComponent$/, async (route) => {
      markPluginRequested();
      await pluginGate;
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ keys: ["stars"] }),
      });
    });
    await page.route("**/bff/csrf", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ token: "test-token" }),
    }));
    await page.route("**/bff/user", (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ platformDomain: "egx.test", elsaStudioPort: 5237 }),
    }));

    await page.goto(`${origin}/studio.html?application=demo`);
    await page.getByRole("link", { name: "Form · main" }).click();
    await pluginRequested;
    assert.equal(await page.locator(".egx-builder").count(), 0,
      "the Studio waits for the plugin list before mounting the builder");
    releasePlugins();
    await page.locator(".component-settings-button-edit").first().waitFor({ state: "attached" });
    await page.locator(".egx-builder [ref='sidebar-component'][data-type='stars']").waitFor();

    const offered = await page.locator(".egx-builder [ref='sidebar-component'][data-type]")
      .evaluateAll((elements) => elements.map((element) => element.dataset.type).sort());
    assert.deepEqual(offered, [...supportedTypes, "stars"].sort());
    assert.match(
      await page.locator(".egx-builder [ref='sidebar-component'][data-type='stars']").innerText(),
      /Stars/,
    );

    // Drag Stars in and check every setting that means nothing for a rating is hidden.
    await page.locator("[ref='sidebar-component'][data-type='stars']")
      .dragTo(page.locator(".egx-builder .formio-component-name").first(), { targetPosition: { x: 20, y: 8 } });
    await page.locator(".component-edit-container").waitFor({ state: "visible" });
    const settings = await page.locator(".component-edit-container").innerText();
    for (const title of [
      "Logic", "Custom Validation", "JSONLogic Validation", "Calculated Value", "Conditional",
      "Minimum Length", "Maximum Length", "Regular Expression Pattern", "Prefix", "Suffix",
      "Placeholder", "Input Mask", "Display Mask",
    ]) assert.equal(settings.includes(title), false, `stars settings still offer ${title}`);
    await page.locator(".component-edit-container [ref='saveButton']").click();
    await page.locator(".egx-builder .formio-component-stars").waitFor();

    // A language switch keeps the unsaved component and localizes the palette entry.
    await page.getByRole("button", { name: "Language" }).click();
    await page.getByRole("menuitemradio", { name: /العربية/ }).click();
    await page.locator("html[lang='ar']").waitFor();
    await page.locator(".egx-builder [ref='sidebar-component'][data-type='stars']").waitFor();
    assert.match(
      await page.locator(".egx-builder [ref='sidebar-component'][data-type='stars']").innerText(),
      /تقييم/,
    );
    assert.equal(await page.locator(".egx-builder .formio-component-stars").count(), 1,
      "a language switch dropped the unsaved stars component");
  });
  assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
});

test("the builder ships in the Studio bundle only (AC1)", async () => {
  // `component-edit-container` is WebformBuilder's edit dialog: builder UI, in no renderer.
  const runtime = await sources("runtime.html");
  const studio = await sources("studio.html");
  assert.equal(runtime.some((source) => source.includes("component-edit-container")), false,
    "the Runtime bundle loads the builder");
  assert.equal(studio.some((source) => source.includes("component-edit-container")), true,
    "the Studio bundle is missing the builder");

  const studioFiles = await jsGraph("studio.html");
  const runtimeFiles = await jsGraph("runtime.html");
  assert.equal([...runtimeFiles].some((file) => studioFiles.has(file) && file.includes("studio-")), false,
    "the Runtime bundle loads a Studio chunk");
});
