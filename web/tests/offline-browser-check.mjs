import assert from "node:assert/strict";
import { createServer } from "node:http";
import { test } from "node:test";
import { offlinePassed, offlineReport, withDistServer, withOfflineBrowser } from "./offline-browser.mjs";
import { pages } from "./pages.mjs";

async function stubPlatformApis(page) {
  await page.route("**/bff/preferences", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({ language: "en" }),
  }));
  await page.route("**/bff/user", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({ groups: [] }),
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
  await page.route("**/api/runtime/outage-notices", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({ notices: [] }),
  }));
  await page.route("**/api/tasks**", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: "[]",
  }));
  await page.route("**/api/runtime/forms/main", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({
      kind: "Form",
      key: "main",
      version: 1,
      content: JSON.stringify({
        display: "form",
        components: [{ type: "textfield", key: "name", label: "Name", input: true }],
      }),
    }),
  }));
  await page.route("**/api/design/applications", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({ applications: [
      { id: "5eed0000-0000-4000-8000-000000000001", slug: "disclosure", name: "Disclosure", roles: ["creator"] },
    ] }),
  }));
  await page.route("**/api/design/applications/disclosure/definitions", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({ definitions: [
      { kind: "Form", key: "main", draftRevision: 1, activeVersion: null, differsFromActive: false },
      { kind: "DataModel", key: "Disclosure", draftRevision: 1, activeVersion: null, differsFromActive: false },
    ] }),
  }));
  await page.route("**/api/design/applications/disclosure/definitions/Form/main", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({
      content: JSON.stringify({
        display: "form",
        components: [{ type: "textfield", key: "name", label: "Name", input: true }],
      }),
      revision: 1,
      canEdit: true,
    }),
  }));
  await page.route("**/api/design/applications/disclosure/definitions/DataModel/Disclosure", (route) => route.fulfill({
    status: 200,
    contentType: "application/json",
    body: JSON.stringify({
      content: JSON.stringify({ fields: [{ name: "amount", type: "number", required: true }] }),
      revision: 1,
      canEdit: true,
    }),
  }));
}

test("Offline_no_external_requests", async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    await withOfflineBrowser(origin, offline, async (page) => {
      await stubPlatformApis(page);
      for (const entry of pages) {
        await page.goto(`${origin}${entry.path}`);
        await page.locator("#root").waitFor({ state: "attached" });
        await page.waitForLoadState("networkidle");
      }
    });
    assert.deepEqual(offline.externalRequests, []);
    assert.deepEqual(offline.sameOriginFailures, []);
    assert.deepEqual(offline.pageErrors, []);
    assert.equal(offlinePassed(offline), true, JSON.stringify(offline));
  });
});

async function listen(t, server) {
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  t.after(() => new Promise((resolve) => server.close(resolve)));
  return `http://127.0.0.1:${server.address().port}`;
}

test("the browser reaches only the preview origin, including after redirects", async (t) => {
  const unexpected = [];
  const outside = createServer((request, response) => {
    unexpected.push(request.url);
    response.writeHead(200, { "Access-Control-Allow-Origin": "*" }).end();
  });
  outside.on("upgrade", (request, socket) => {
    unexpected.push(request.url);
    socket.destroy();
  });
  const otherOrigin = await listen(t, outside);
  const previewOrigin = await listen(t, createServer((request, response) => {
    if (request.url === "/redirect") {
      response.writeHead(302, { Location: "/next" }).end();
    } else if (request.url === "/next") {
      response.writeHead(302, { Location: `${otherOrigin}/redirected` }).end();
    } else {
      response.writeHead(200, { "Content-Type": "text/html" }).end("<title>Local preview</title>");
    }
  }));

  const offline = offlineReport();
  await withOfflineBrowser(previewOrigin, offline, async (page) => {
    await page.goto(previewOrigin);
    assert.equal(await page.title(), "Local preview");
    assert.equal(offlinePassed(offline), true);
    await page.evaluate(async (origin) => {
      await fetch(`${origin}/direct`).catch(() => {});
      await fetch("/redirect").catch(() => {});
      await new Promise((resolve) => {
        const socket = new WebSocket(`${origin.replace("http:", "ws:")}/socket`);
        socket.addEventListener("error", resolve, { once: true });
        socket.addEventListener("open", () => {
          socket.close();
          resolve();
        }, { once: true });
      });
    }, otherOrigin);
  });

  assert.deepEqual(unexpected, []);
  const denied = offline.externalRequests.map(({ url }) => url);
  assert.ok(denied.includes(`${otherOrigin}/direct`), JSON.stringify(denied));
  assert.ok(denied.includes(`${otherOrigin}/redirected`), JSON.stringify(denied));
  assert.ok(denied.some((url) => url.endsWith("/socket") || url === new URL(otherOrigin).host), JSON.stringify(denied));
  assert.equal(offlinePassed(offline), false);
});
