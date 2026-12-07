import assert from "node:assert/strict";
import { createServer } from "node:http";
import { test } from "node:test";
import { offlinePassed, offlineReport, withOfflineBrowser } from "./offline-browser.mjs";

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
