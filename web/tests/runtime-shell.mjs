// #177: the Runtime shell in a real browser, with two users and the internet blocked. Both
// users share one in-memory API: A claims and completes the task, B sees an empty queue
// afterwards. The completion body carries only the writable field, and the home reaches
// every screen by link (no URL typing).
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { test } from "node:test";
import { expect } from "playwright/test";
import { offlineReport, withDistServer, withOfflineBrowser, withOfflineBrowsers } from "./offline-browser.mjs";

const require = createRequire(import.meta.url);

const applicationId = "11111111-1111-1111-1111-111111111111";
const taskId = "5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f";
const recordId = "9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c";

const stepForm = {
  display: "form",
  entity: "Disclosure",
  components: [
    { type: "textfield", key: "title", label: "Title" },
    { type: "number", key: "amount", label: "Amount" },
    { type: "textarea", key: "decisionNote", label: "Decision note" },
    { type: "button", key: "submit", label: "Submit", action: "submit" },
  ],
};

const startForm = {
  display: "form",
  entity: "Disclosure",
  components: [{ type: "textfield", key: "name", label: "Name", input: true }],
};

function json(body, status = 200) {
  return { status, contentType: "application/json", body: JSON.stringify(body) };
}

function createStore() {
  return {
    state: "Queued",
    claimedBy: null,
    revision: 1,
    processing: false,
  };
}

function shell(page, store, user) {
  const requests = { complete: [], claim: 0 };

  page.route("**/bff/preferences", (route) => route.fulfill(json({ language: user.locale })));
  page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
  // #215: the shell reads the session's groups to decide whether to show the Admin nav.
  page.route("**/bff/user", (route) => route.fulfill(json({ groups: user.groups ?? [] })));
  page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
  page.route("**/api/runtime/context", (route) => route.fulfill(json({
    applicationId, slug: "hr", name: "HR", partnerMode: "internal",
  })));
  page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
  page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [], landingPage: null })));
  page.route("**/api/runtime/forms/main", (route) => route.fulfill(json({
    kind: "Form", key: "main", version: 1, content: JSON.stringify(startForm),
  })));

  page.route("**/api/tasks**", async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const method = request.method();
    if (url.pathname === "/api/tasks" && method === "GET") {
      const visible = store.state === "Queued" || store.claimedBy === user.id;
      return route.fulfill(json(visible ? [{
        id: taskId,
        applicationId,
        name: "Review disclosure",
        revision: store.revision,
        state: store.state,
        assignmentRule: "role",
        assigneeId: null,
        assignmentRole: "examiner",
        claimedBy: store.claimedBy,
      }] : []));
    }
    const match = /^\/api\/tasks\/([^/]+)(?:\/(claim|release|complete|save|reassign|assignable))?$/.exec(url.pathname);
    if (!match) return route.fallback();
    const action = match[2];
    if (action === "assignable" && method === "GET") {
      return route.fulfill(json({
        taskRole: "examiner",
        roles: ["examiner"],
        role: "examiner",
        users: [],
      }));
    }
    if (!action && method === "GET") {
      return route.fulfill(json({
        task: {
          id: taskId,
          applicationId,
          name: "Review disclosure",
          revision: store.revision,
          state: store.state,
          formKey: "disclosure.review",
          formVersion: 1,
          recordId,
          allowedOutcomes: ["Accept", "Return"],
        },
        formSchema: stepForm,
        record: {
          id: recordId,
          entity: "Disclosure",
          revision: 2,
          dataModelVersion: 1,
          data: { title: "Disclosure", amount: 250000, decisionNote: "" },
        },
        allowedOutcomes: ["Accept", "Return"],
        writableFields: ["decisionNote"],
        completedFacts: store.state === "Completed"
          ? { completedBy: store.claimedBy, outcome: "Accept", completedAt: new Date().toISOString() }
          : null,
        processing: store.processing,
      }));
    }
    const body = request.postData() ? JSON.parse(request.postData()) : {};
    if (action === "claim") {
      requests.claim += 1;
      if (store.state !== "Queued") return route.fulfill(json({ error: "stale_revision" }, 409));
      store.state = "Claimed";
      store.claimedBy = user.id;
      store.revision += 1;
      return route.fulfill(json({ id: taskId, revision: store.revision, state: "Claimed" }));
    }
    if (action === "complete") {
      requests.complete.push(body);
      store.state = "Completed";
      store.revision += 1;
      store.processing = true;
      setTimeout(() => { store.processing = false; }, 300);
      return route.fulfill(json({
        id: taskId, revision: store.revision, outcome: body.outcome, state: "Completed", processing: true,
      }));
    }
    if (action === "release") {
      store.state = "Queued";
      store.claimedBy = null;
      store.revision += 1;
      return route.fulfill(json({ id: taskId, revision: store.revision, state: "Queued" }));
    }
    if (action === "save") return route.fulfill(json({ id: taskId, revision: store.revision, state: store.state }));
    return route.fulfill(json({ id: taskId, revision: store.revision }));
  });
  return requests;
}

test("Runtime_shell_navigates_and_completes_task", { timeout: 90_000 }, async () => {
  await withDistServer(async (origin) => {
    const store = createStore();
    const offline = offlineReport();
    await withOfflineBrowsers(origin, offline, 2, async ([first, second]) => {
      const aRequests = shell(first, store, { id: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", locale: "ar" });
      const bRequests = shell(second, store, { id: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", locale: "en" });

      // A lands on Home, in Arabic RTL, and reaches the inbox by link.
      await first.goto(`${origin}/`);
      await expect(first.locator("html")).toHaveAttribute("dir", "rtl");
      await expect(first.getByRole("heading", { name: "HR" })).toBeVisible();
      // Home also offers a My tasks card, so take the menu link, the first in document order.
      await first.getByRole("link", { name: "مهامي" }).first().click();
      await expect(first).toHaveURL(`${origin}/tasks`);
      // A queued task has no link until it is claimed; claiming opens it.
      await expect(first.getByRole("cell", { name: "Review disclosure" })).toBeVisible();
      await expect(first.getByRole("link", { name: "Review disclosure" })).toHaveCount(0);
      await first.getByRole("button", { name: "خذ المهمة" }).click();

      // Open it: the read-only amount is disabled, the decision note is writable.
      await expect(first).toHaveURL(new RegExp(`/tasks/${taskId}`));
      const inputs = first.locator(".egx-renderer input, .egx-renderer textarea");
      await expect(inputs).toHaveCount(3);
      await expect(inputs.nth(1)).toBeDisabled();
      await expect(inputs.nth(2)).toBeEnabled();
      await inputs.nth(2).fill("Approved");

      await first.getByRole("button", { name: "Accept" }).click();
      await expect(first.getByText("تم الإكمال، قيد المعالجة…")).toBeVisible();
      // The 2 s poll sees the resume acknowledged and clears the banner.
      await expect(first.getByText("تم الإكمال، قيد المعالجة…")).toBeHidden({ timeout: 15_000 });

      // Only the writable field left the browser, and it completed once.
      assert.equal(aRequests.complete.length, 1);
      assert.deepEqual(aRequests.complete[0].data, { decisionNote: "Approved" });
      assert.equal(aRequests.complete[0].outcome, "Accept");

      // B sees an empty queue: A's completed task is not B's work.
      await second.goto(`${origin}/tasks`);
      await expect(second.getByText("You have no tasks.")).toBeVisible();
      assert.equal(bRequests.complete.length, 0);
      assert.equal(bRequests.claim, 0);
    });

    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
    const failures = offline.sameOriginFailures.filter((failure) => !failure.url.endsWith("/favicon.ico"));
    assert.deepEqual(failures, [], "a same-origin request failed");
  });
});

// #400: Step Field Access in Arabic RTL — a Read field is disabled, a Hidden field is absent,
// and the writable field is filled and submitted using the keyboard only.
test("Step_field_access_rtl", { timeout: 90_000 }, async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      const store = createStore();
      store.state = "Claimed";
      store.claimedBy = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
      const sent = [];
      page.route("**/bff/preferences", (route) => route.fulfill(json({ language: "ar" })));
      page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
      page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
      page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
      page.route("**/api/runtime/context", (route) => route.fulfill(json({
        applicationId, slug: "hr", name: "الموارد البشرية", partnerMode: "internal", canDesign: false,
      })));
      page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [], landingPage: null })));
      page.route(`**/api/tasks/${taskId}**`, (route) => {
        if (route.request().method() === "POST") {
          sent.push(JSON.parse(route.request().postData() ?? "{}"));
          return route.fulfill(json({ id: taskId, revision: 2, outcome: "Accept", state: "Completed", processing: false }));
        }
        return route.fulfill(json({
          task: {
            id: taskId, applicationId, name: "مراجعة الإفصاح", revision: 1, state: "Claimed",
            formKey: "disclosure.review", formVersion: 1, recordId, allowedOutcomes: ["Accept"],
          },
          formSchema: {
            display: "form",
            entity: "Disclosure",
            components: [
              { type: "number", key: "amount", label: "المبلغ" },
              { type: "textfield", key: "note", label: "ملاحظة المراجع" },
            ],
          },
          record: {
            id: recordId, entity: "Disclosure", revision: 1, dataModelVersion: 1,
            data: { amount: 1200, note: "" },
          },
          allowedOutcomes: ["Accept"],
          writableFields: ["note"],
          processing: false,
        }));
      });

      await page.goto(`${origin}/tasks/${taskId}`);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
      const inputs = page.locator(".egx-renderer input");
      await expect(inputs).toHaveCount(2);
      await expect(inputs.nth(0)).toBeDisabled();
      await expect(inputs.nth(1)).toBeEnabled();
      await expect(page.getByText("الراتب")).toHaveCount(0);

      // Keyboard only: Tab past the disabled amount reaches the note, type, then Tab to Accept.
      await page.locator("body").press("Tab");
      const noteInput = page.locator("#note, input[name='data[note]']").first();
      for (let step = 0; step < 15 && !(await noteInput.evaluate((el) => el === document.activeElement)); step++) {
        await page.keyboard.press("Tab");
      }
      await expect(noteInput).toBeFocused();
      await page.keyboard.type("تمت المراجعة");
      for (let step = 0; step < 15; step++) {
        const label = await page.evaluate(() => document.activeElement?.textContent ?? "");
        if (label.includes("Accept")) break;
        await page.keyboard.press("Tab");
      }
      await expect(page.getByRole("button", { name: "Accept" })).toBeFocused();
      await page.keyboard.press("Enter");

      await expect.poll(() => sent.length).toBe(1);
      assert.deepEqual(sent[0].data, { note: "تمت المراجعة" });

      await page.addScriptTag({ path: require.resolve("axe-core/axe.min.js") });
      const axe = await page.evaluate(async () => window.axe.run(
        document.querySelector("section[aria-labelledby='task-title']"),
        { runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"] } },
      ));
      assert.deepEqual(axe.violations, []);
    });
    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
    const failures = offline.sameOriginFailures.filter((failure) => !failure.url.endsWith("/favicon.ico"));
    assert.deepEqual(failures, [], "a same-origin request failed");
  });
});

// Checkpoint C: the Start screen opens the Entry Point's Form.io Form. Its `day` component
// submits MM/DD/YYYY and 00/00/0000 when empty; the Entry Point start must carry the Form.io
// value unchanged (the server validates and canonicalises it) and omit the empty sentinel.
test("Runtime_start_sends_the_Form_io_day_value", { timeout: 90_000 }, async () => {
  const entryPoint = {
    key: "disclosure", formKey: "disclosure", workflowKey: "disclosure", recordEntity: "Disclosure",
  };
  const dateForm = {
    display: "form",
    entity: "Disclosure",
    components: [{ type: "day", key: "incidentDate", label: "Incident date" }],
  };
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      const starts = [];
      page.route("**/bff/preferences", (route) => route.fulfill(json({ language: "en" })));
      page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
      page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
      page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
      page.route("**/api/runtime/context", (route) => route.fulfill(json({
        applicationId, slug: "hr", name: "HR", partnerMode: "internal",
      })));
      page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [], landingPage: null })));
      page.route("**/api/runtime/entry-points", (route) =>
        route.fulfill(json({ items: [entryPoint] })));
      page.route("**/api/runtime/forms/disclosure", (route) => route.fulfill(json({
        kind: "Form", key: "disclosure", version: 1, content: JSON.stringify(dateForm),
      })));
      page.route("**/api/runtime/entry-points/disclosure/start", (route) => {
        const body = JSON.parse(route.request().postData() ?? "{}");
        starts.push(body);
        return route.fulfill(json({ startId: body.startId, recordId }, 202));
      });

      await page.goto(`${origin}/`);
      await page.getByRole("button", { name: "disclosure" }).click();
      await page.locator("#incidentDate-month").selectOption({ label: "December" });
      await page.locator("#incidentDate-day").fill("14");
      await page.locator("#incidentDate-year").fill("2026");
      await page.getByRole("button", { name: "Start" }).click();
      await expect.poll(() => starts.length).toBe(1);
      assert.equal(starts[0].data.incidentDate, "12/14/2026");

      // Empty is Form.io's 00/00/0000 sentinel: a create omits the field and still succeeds.
      await page.getByRole("button", { name: "disclosure" }).click();
      await page.getByRole("button", { name: "Start" }).click();
      await expect.poll(() => starts.length).toBe(2);
      assert.equal("incidentDate" in starts[1].data, false);
    });
    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
    const failures = offline.sameOriginFailures.filter((failure) => !failure.url.endsWith("/favicon.ico"));
    assert.deepEqual(failures, [], "a same-origin request failed");
  });
});

// #118: the Report viewer route renders in Arabic RTL offline, exports PDF/Excel with the CSRF
// token, and starts the Telerik viewer without any outbound request.
test("Viewer_offline_rtl_export", { timeout: 90_000 }, async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      const runs = [];
      page.route("**/bff/preferences", (route) => route.fulfill(json({ language: "ar" })));
      page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
      page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
      page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
      page.route("**/api/runtime/context", (route) => route.fulfill(json({
        applicationId, slug: "hr", name: "الموارد البشرية", partnerMode: "internal",
      })));
      page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [] })));
      page.route("**/api/runtime/reports/orders-by-partner?**", (route) => route.fulfill(json({
        key: "orders-by-partner",
        title: "الطلبات حسب الشريك",
        parameters: [{ name: "from", type: "date", required: true }],
        viewer: { serviceUrl: "/api/runtime/reports/orders-by-partner/telerik", language: "ar" },
      })));
      page.route("**/api/runtime/reports/orders-by-partner/telerik/**", (route) => {
        const path = new URL(route.request().url()).pathname;
        if (path.endsWith("/configuration")) return route.fulfill(json({ serviceVersion: "20.3.26.1216" }));
        if (path.endsWith("/formats")) return route.fulfill(json([{ name: "PDF", extension: ".pdf" }]));
        if (path.endsWith("/clients")) return route.fulfill(json({ clientId: "c1", keepAlive: true, sessionTimeout: 600 }));
        if (path.endsWith("/instances")) return route.fulfill(json({ instanceId: "i1" }));
        return route.fulfill(json({}));
      });
      page.route("**/api/runtime/reports/orders-by-partner/run", async (route) => {
        const body = JSON.parse(route.request().postData() ?? "{}");
        runs.push({ body, csrf: route.request().headers()["x-csrf-token"] });
        if (body.format === "viewer")
          return route.fulfill(json({ runId: recordId, serviceUrl: "/api/runtime/reports/orders-by-partner/telerik", language: "ar" }));
        const bytes = body.format === "pdf" ? Buffer.from("%PDF-1.4\n%egx\n") : Buffer.from("PK\x03\x04egx");
        return route.fulfill({
          status: 200,
          contentType: body.format === "pdf"
            ? "application/pdf"
            : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
          body: bytes,
        });
      });

      await page.goto(`${origin}/reports/orders-by-partner`);
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
      await expect(page.getByRole("region", { name: "الطلبات حسب الشريك" })).toBeVisible();
      await page.getByLabel(/from/).fill("2026-01-01");

      for (const format of ["pdf", "xlsx"]) {
        const download = page.waitForEvent("download");
        await page.getByRole("button", { name: format === "pdf" ? "تصدير PDF" : "تصدير Excel" }).click();
        const file = await download;
        assert.equal(file.suggestedFilename(), `orders-by-partner.${format}`);
      }
      await page.getByRole("button", { name: "معاينة" }).click();
      await expect(page.locator("section[aria-labelledby='report-title'] [dir='rtl'].k-rtl")).toBeVisible();
      assert.deepEqual(runs.map((run) => run.body.format), ["pdf", "xlsx", "viewer"]);
      assert.ok(runs.every((run) => run.csrf === "test-token" && run.body.parameters.from === "2026-01-01"));
    });
    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
  });
});

// #76 (ADR-0027): the External login links a bilingual privacy notice; /privacy renders it in
// the language the shell is in, with the account, cookie, audit and retention facts.
test("Privacy_page_renders", { timeout: 90_000 }, async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      page.route("**/bff/preferences", (route) => route.fulfill(json({ language: "en" })));
      page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
      page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
      page.route("**/api/runtime/context", (route) => route.fulfill(json({
        applicationId, slug: "hr", name: "HR", partnerMode: "external",
      })));
      page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [], landingPage: null })));

      await page.goto(`${origin}/`);
      await page.getByRole("link", { name: "Privacy notice" }).click();
      await expect(page).toHaveURL(`${origin}/privacy`);
      await expect(page.getByRole("heading", { name: "Privacy notice" })).toBeVisible();
      await expect(page.getByText("Session cookie")).toBeVisible();
      await expect(page.getByText(/Retention/)).toBeVisible();

      // The notice follows the shell's language; Arabic is RTL.
      await page.getByRole("button", { name: /Language/ }).click();
      await page.getByRole("menuitemradio", { name: /العربية/ }).click();
      await expect(page.getByRole("heading", { name: "إشعار الخصوصية" })).toBeVisible();
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
    });
    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
    const failures = offline.sameOriginFailures.filter((failure) => !failure.url.endsWith("/favicon.ico"));
    assert.deepEqual(failures, [], "a same-origin request failed");
  });
});

// #494: at 1280 px both Admin tables show every action without scrolling sideways; on a narrower
// window the table may scroll but the page must not.
test("Admin_tables_keep_row_actions_visible", { timeout: 90_000 }, async () => {
  const instanceId = "9a4f2b7d-1e8c-4a51-8f1c-2a4e6c1f4c9e";
  const incident = {
    id: recordId, kind: "activity_faulted", state: "open", attempt: 3, workflowInstanceId: instanceId,
    dataOperationKey: "supplier-invoices.create", openedAt: "2026-12-29T12:20:05.821758+00:00",
    detail: { outcome: "outcome_uncertain", errorCode: "secret_store_unavailable" },
  };
  const source = (id, key, name, kind, settings) => ({
    id, applicationId, key, name, kind, mode: "read_write", isProduction: true,
    secretReference: `bao://secret/data/applications/${applicationId}/${key}`,
    allowedHosts: ["10.0.0.0/24"], settings: JSON.stringify(settings),
  });
  const sources = [
    source(taskId, "supplier-invoices", "Supplier invoices database", "postgres",
      { host: "db.internal", port: 5432, database: "erp", username: "reader" }),
    source(recordId, "market-announcements", "Market announcements", "sample-http", {}),
  ];
  const screens = [
    { path: "/admin/applications/hr/incidents", rows: 1, actions: 3, texts: [instanceId] },
    { path: `/admin/applications/${applicationId}/data-sources`, rows: 2, actions: 6,
      texts: sources.flatMap((row) => [row.key, row.name, row.secretReference]) },
  ];

  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      let language;
      page.route("**/bff/preferences", (route) => route.fulfill(json({ language })));
      page.route("**/bff/user", (route) => route.fulfill(json({ groups: ["egx-admins"] })));
      page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
      page.route("**/api/runtime/context", (route) => route.fulfill(json({
        applicationId, slug: "hr", name: "HR", partnerMode: "internal",
      })));
      page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [], landingPage: null })));
      page.route("**/api/admin/applications/hr/incidents**", (route) => route.fulfill(json({ items: [incident], nextAfter: null })));
      page.route("**/api/admin/data-sources?**", (route) => route.fulfill(json({ items: sources })));
      page.route("**/api/admin/data-sources/kinds?**", (route) => route.fulfill(json({
        items: [{ key: "sample-http", displayName: "Sample HTTP" }],
      })));

      const container = page.locator("[data-slot='table-container']");
      const expectTableFits = async (label) => {
        const width = await container.evaluate((el) => [el.scrollWidth, el.clientWidth]);
        assert.ok(width[0] <= width[1], `${label}: the table is ${width[0]} px wide in ${width[1]} px`);
      };

      for (const locale of ["ar", "en"]) {
        for (const colorScheme of ["light", "dark"]) {
          language = locale;
          await page.emulateMedia({ colorScheme });
          for (const screen of screens) {
            const label = `${screen.path} ${locale} ${colorScheme}`;
            await page.setViewportSize({ width: 1280, height: 900 });
            await page.goto(`${origin}${screen.path}`);
            await expect(page.locator("html")).toHaveAttribute("dir", locale === "ar" ? "rtl" : "ltr");
            await expect(container.locator("tbody tr")).toHaveCount(screen.rows);
            await page.evaluate(() => document.fonts.ready);

            await expectTableFits(label);
            const buttons = container.locator("tbody button");
            await expect(buttons).toHaveCount(screen.actions);
            for (const target of [...await buttons.all(),
              ...screen.texts.map((text) => container.getByText(text, { exact: true }))]) {
              const box = await target.boundingBox();
              assert.ok(box.x >= 0 && box.x + box.width <= 1280, `${label}: outside the window ${JSON.stringify(box)}`);
            }

            // The open Edit row must not push the actions out again.
            const edit = container.locator("button[aria-expanded]").first();
            if (await edit.count()) {
              await edit.click();
              await expect(container.locator("tbody tr")).toHaveCount(screen.rows + 1);
              await expectTableFits(`${label} editing`);
            }

            for (const width of [1024, 390]) {
              await page.setViewportSize({ width, height: 900 });
              const root = await page.evaluate(() =>
                [document.documentElement.scrollWidth, document.documentElement.clientWidth]);
              assert.ok(root[0] <= root[1], `${label}: the page scrolls sideways at ${width} px (${root})`);
            }
          }
        }
      }
    });
    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
  });
});

// #553: on a phone the open menu lies above its dark layer and the header, and its links work.
test("Phone_menu_is_above_its_layer", { timeout: 90_000 }, async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      let language = "en";
      let layoutTemplate = "sidebar";
      page.route("**/bff/preferences", (route) => route.fulfill(json({ language })));
      page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
      page.route("**/bff/user", (route) => route.fulfill(json({ groups: [] })));
      page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/outage-notices", (route) => route.fulfill(json({ notices: [] })));
      page.route("**/api/runtime/context", (route) => route.fulfill(json({
        applicationId, slug: "hr", name: "HR", partnerMode: "internal",
      })));
      page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/runtime/entry-points", (route) => route.fulfill(json({ items: [] })));
      page.route("**/api/delegations**", (route) => route.fulfill(json({ items: [], roles: [] })));
      page.route("**/api/tasks**", (route) => route.fulfill(json([])));
      page.route("**/api/runtime/navigation", (route) => route.fulfill(json({
        theme: {
          nameArabic: "HR", nameEnglish: "HR", logo: null, primary: "#0f766e", secondary: "#b45309",
          background: "#ffffff", text: "#111827", font: "Noto Sans Arabic", cornerRadius: "0.5rem",
          density: "regular", mode: "light", layoutTemplate,
        },
        menu: [], landingPage: null,
      })));
      await page.setViewportSize({ width: 390, height: 800 });

      for (language of ["en", "ar"]) {
        for (layoutTemplate of ["sidebar", "topbar", "portal"]) {
          await page.goto(`${origin}/tasks`);
          await expect(page.locator("html")).toHaveAttribute("dir", language === "ar" ? "rtl" : "ltr");
          await expect(page.locator(`[data-shell="${layoutTemplate}"]`)).toBeVisible();
          const toggle = page.locator('header [aria-controls="app-navigation"]');
          const nav = page.locator("#app-navigation");

          await toggle.click();
          const box = await nav.boundingBox();
          assert.equal(box.x, language === "ar" ? 390 - box.width : 0, "the menu opens on the start side");
          // Playwright clicks only what is not covered, so these two fail under the dark layer.
          await nav.getByRole("button").first().click({ timeout: 5000 });
          await expect(nav).toBeHidden();

          await toggle.click();
          await nav.locator('a[href="/delegations"]').click({ timeout: 5000 });
          await expect(page).toHaveURL(`${origin}/delegations`);
          await expect(nav).toBeHidden();

          // A tap beside the menu, also over the header, closes it.
          await toggle.click();
          await expect(nav).toBeVisible();
          await page.mouse.click(language === "ar" ? 20 : 370, 20);
          await expect(nav).toBeHidden();
        }
      }
    });
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
  });
});
