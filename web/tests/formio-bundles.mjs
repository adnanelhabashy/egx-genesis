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
  "attachment", "button", "checkbox", "columns", "datetime", "day", "email", "fieldset", "localisedText",
  "number", "panel", "radio", "select", "selectboxes", "textarea", "textfield",
];

async function withBundles(offline, run) {
  const server = createServer(async (request, response) => {
    const pathname = new URL(request.url, "http://local").pathname;
    const file = join(dist, normalize(pathname).replace(/^[/\\]+/, ""));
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
