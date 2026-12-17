// #402: the per-Application Swagger page in a real Chromium against the live test API.
// Signs in with the BFF cookie, authorizes with a Personal API Token, calls one Endpoint
// through Try it out (200), then after the caller revokes the token calls it again (401).
// Driven by ApiDocsTests; config arrives as the first stdin line, "REVOKE" as the next.
import { createInterface } from "node:readline";
import { chromium } from "playwright/test";

const lines = [];
let waiting;
const nextLine = () => lines.length > 0
  ? Promise.resolve(lines.shift())
  : new Promise((resolve) => { waiting = resolve; });
const rl = createInterface({ input: process.stdin });
rl.on("line", (line) => {
  if (waiting) {
    const resolve = waiting;
    waiting = undefined;
    resolve(line);
  } else {
    lines.push(line);
  }
});
rl.on("close", () => {
  if (waiting) {
    const resolve = waiting;
    waiting = undefined;
    resolve(null);
  }
});

let browser;
try {
  const config = JSON.parse(await nextLine());
  const {
    origin, slug, username, password, token,
  } = config;
  const docsPath = `/api/runtime/${slug}/v1/docs`;
  browser = await chromium.launch({
    args: ["--host-resolver-rules=MAP *.egx.test 127.0.0.1"],
  });
  const context = await browser.newContext({ ignoreHTTPSErrors: true });
  const page = await context.newPage();
  page.setDefaultTimeout(20_000);
  page.on("pageerror", (error) => console.error(`pageerror: ${error.message}`));
  page.on("console", (message) => {
    if (message.type() === "error") console.error(`console: ${message.text()}`);
  });

  await page.goto(`${origin}/bff/login?returnUrl=${encodeURIComponent(docsPath)}`);
  await page.locator("#username").fill(username);
  await page.locator("#password").fill(password);
  await page.locator("#kc-login").click();
  await page.waitForURL((url) => url.pathname === docsPath);

  await page.locator(".swagger-ui .info .title").waitFor();
  const pageTitle = await page.locator("head title").textContent();
  if (!pageTitle || !pageTitle.includes("Disclosure API v1"))
    throw new Error(`Unexpected page title: ${pageTitle}`);

  await page.locator(".swagger-ui .btn.authorize").first().click();
  const modal = page.locator(".modal-ux");
  await modal.waitFor();
  await modal.locator("input").first().fill(token);
  await modal.locator(".auth-btn-wrapper .btn.authorize").click();
  await modal.locator(".auth-btn-wrapper .btn.authorize").waitFor({ state: "hidden" });
  await modal.locator("button.close-modal").click();

  const op = page.locator(".swagger-ui .opblock")
    .filter({ has: page.locator('[data-path="/orders"]') }).first();
  await op.locator(".opblock-summary").click();
  await op.getByRole("button", { name: "Try it out" }).click();
  const isCall = (response) => new URL(response.url()).pathname.endsWith("/orders")
    && response.request().method() === "GET";
  const firstPromise = page.waitForResponse(isCall);
  await op.getByRole("button", { name: "Execute" }).click();
  const first = await firstPromise;
  if (first.status() !== 200)
    throw new Error(`Try it out expected 200, got ${first.status()}: ${await first.text()}`);
  const authorization = first.request().headers()["authorization"];
  if (authorization !== `Bearer ${token}`)
    throw new Error(`Try it out did not send the bearer token: ${authorization}`);

  console.log("READY");

  const command = await nextLine();
  if (command?.trim() !== "REVOKE")
    throw new Error(`Expected REVOKE on stdin, got ${String(command)}`);

  // Execute again with the same stored token; the browser still holds the session cookie.
  const responsePromise = page.waitForResponse(isCall);
  await op.getByRole("button", { name: "Execute" }).click();
  const second = await responsePromise;
  if (second.status() !== 401)
    throw new Error(`Revoked token expected 401, got ${second.status()}`);
  const secondAuth = second.request().headers()["authorization"];
  if (secondAuth !== `Bearer ${token}`)
    throw new Error(`Second call did not send the bearer token: ${secondAuth}`);

  console.log(JSON.stringify({ ok: true, first: first.status(), second: second.status() }));
} catch (error) {
  console.error(error?.stack ?? String(error));
  process.exitCode = 1;
} finally {
  await browser?.close();
  rl.close();
}
