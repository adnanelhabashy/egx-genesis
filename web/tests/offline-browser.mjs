import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { fileURLToPath } from "node:url";
import { extname, join, normalize } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { chromium } from "playwright/test";

const webRoot = fileURLToPath(new URL("../", import.meta.url));

export function previewUrl(defaultPort, path = "/") {
  const input = readFileSync(0, "utf8").trim();
  const config = input ? JSON.parse(input) : {};
  return new URL(path, `http://localhost:${config.port ?? defaultPort}`);
}

export function offlinePassed({ externalRequests, sameOriginFailures, consoleErrors, pageErrors }) {
  return [externalRequests, sameOriginFailures, consoleErrors, pageErrors].every((errors) => errors.length === 0);
}

// Keep in sync with SecurityHeaders.ContentSecurityPolicy for the dev OIDC authority
// (the sign-out form's redirect to Keycloak must pass form-action).
export const contentSecurityPolicy =
  "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self' http://localhost:8080; object-src 'none'; report-uri /api/csp-report";

// route.fetch() is sent through the offline proxy, which denies the tunnel, so read the document in Node.
export async function fulfillDocumentWithCsp(route) {
  if (route.request().resourceType() !== "document") return route.fallback();
  const fetched = await fetch(route.request().url());
  const headers = Object.fromEntries(fetched.headers);
  delete headers["content-encoding"];
  delete headers["content-length"];
  headers["content-security-policy"] = contentSecurityPolicy;
  await route.fulfill({ status: fetched.status, headers, body: Buffer.from(await fetched.arrayBuffer()) });
}

export function offlineReport() {
  return { externalRequests: [], sameOriginFailures: [], consoleErrors: [], pageErrors: [] };
}

export async function withOfflineBrowsers(allowedOrigin, offline, count, run, options = {}) {
  // Chromium follows redirects below Playwright's request routing layer.
  // Bypass the proxy only for the preview origin, and reject every other
  // connection here, including tunnels and WebSocket upgrades.
  const denyConnection = (type, request, socket) => {
    offline.externalRequests.push({ type, url: request.url });
    socket.end("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
  };
  const proxy = createServer((request, response) => {
    offline.externalRequests.push({ type: "http", url: request.url });
    response.writeHead(403, { Connection: "close" }).end();
  });
  proxy.on("connect", (request, socket) => denyConnection("connect", request, socket));
  proxy.on("upgrade", (request, socket) => denyConnection("websocket", request, socket));
  await new Promise((resolve, reject) => {
    proxy.once("error", reject);
    proxy.listen(0, "127.0.0.1", resolve);
  });

  let browser;
  try {
    const bypassList = [`<-loopback>`, allowedOrigin, ...(options.bypass ?? [])].join(",");
    browser = await chromium.launch({
      proxy: { server: `http://127.0.0.1:${proxy.address().port}` },
      args: [`--proxy-bypass-list=${bypassList}`, ...(options.args ?? [])],
    });
    const pages = [];
    for (let index = 0; index < count; index++) {
      const context = await browser.newContext({
        serviceWorkers: "block",
        ignoreHTTPSErrors: Boolean(options.ignoreHTTPSErrors),
      });
      context.on("response", (response) => {
        if (new URL(response.url()).origin === allowedOrigin && response.status() >= 400) {
          offline.sameOriginFailures.push({ url: response.url(), status: response.status() });
        }
      });
      context.on("requestfailed", (request) => {
        // A navigation aborts in-flight assets (e.g. a webfont): Playwright reports those
        // as requestfailed, but they are not a failed request.
        const error = request.failure()?.errorText;
        if (new URL(request.url()).origin === allowedOrigin && error !== "net::ERR_ABORTED") {
          offline.sameOriginFailures.push({ url: request.url(), error });
        }
      });
      const page = await context.newPage();
      page.setDefaultTimeout(20_000);
      page.on("pageerror", (error) => offline.pageErrors.push(error.message));
      page.on("console", (message) => {
        if (message.type() === "error") offline.consoleErrors.push(message.text());
      });
      pages.push(page);
    }
    return await run(pages);
  } finally {
    try {
      await browser?.close();
    } finally {
      await new Promise((resolve) => proxy.close(resolve));
    }
  }
}

export async function withOfflineBrowser(allowedOrigin, offline, run, options = {}) {
  return withOfflineBrowsers(allowedOrigin, offline, 1, ([page]) => run(page), options);
}

export async function withDistServer(run) {
  const dist = fileURLToPath(new URL("../dist/", import.meta.url));
  const contentTypes = {
    ".html": "text/html; charset=utf-8",
    ".js": "text/javascript; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".woff": "font/woff",
    ".woff2": "font/woff2",
    ".svg": "image/svg+xml",
  };
  const server = createServer(async (request, response) => {
    const pathname = new URL(request.url, "http://127.0.0.1").pathname;
    // Like the nginx bundle (try_files): extensionless SPA routes fall back to the entry document.
    const target = extname(pathname) ? pathname
      : pathname.startsWith("/studio/") ? "/studio.html" : "/runtime.html";
    try {
      const body = await readFile(join(dist, normalize(target).replace(/^[/\\]+/, "")));
      response.writeHead(200, { "Content-Type": contentTypes[extname(target)] ?? "application/octet-stream" });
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
    return await run(`http://127.0.0.1:${server.address().port}`);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
}

export async function withOfflinePreview(url, offline, run) {
  const vite = spawn(
    join(webRoot, "node_modules", ".bin", "vite"),
    ["preview", "--strictPort", "--port", url.port],
    { cwd: webRoot, stdio: ["ignore", "ignore", "inherit"] },
  );
  let spawnError;
  vite.on("error", (error) => { spawnError = error; });
  try {
    for (let attempt = 0; attempt < 50; attempt++) {
      if (spawnError) throw spawnError;
      if (vite.exitCode !== null) throw new Error("Vite preview exited before it was ready");
      const response = await fetch(url, {
        redirect: "manual",
        signal: AbortSignal.timeout(500),
      }).catch(() => undefined);
      await response?.body?.cancel();
      if (response?.ok) {
        return await withOfflineBrowser(url.origin, offline, async (page) => {
          await page.route("**/*", fulfillDocumentWithCsp);
          await page.goto(url.href);
          return run(page);
        });
      }
      await delay(100);
    }
    throw new Error(`Vite preview did not come up on ${url}`);
  } finally {
    vite.kill();
  }
}
