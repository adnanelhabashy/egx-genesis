// Issue #185: Elsa Studio's document carries its policy and the shell loads with no CSP violation.
import { readFileSync } from "node:fs";
import { chromium } from "playwright/test";

const { studioUrl, username, password } = JSON.parse(readFileSync(0, "utf8"));
const origin = new URL(studioUrl).origin;
const browser = await chromium.launch({
  args: ["--host-resolver-rules=MAP *.egx.test 127.0.0.1"],
});
try {
  const page = await browser.newPage({ ignoreHTTPSErrors: true });
  page.setDefaultTimeout(20_000);
  const documents = [];
  const consoleErrors = [];
  const pageErrors = [];
  page.on("console", (message) => {
    if (message.type() === "error") consoleErrors.push(message.text());
  });
  page.on("pageerror", (error) => pageErrors.push(error.message));
  page.on("response", (response) => {
    if (new URL(response.url()).origin === origin && response.request().resourceType() === "document")
      documents.push(response.headers()["content-security-policy"] ?? "");
  });
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener("securitypolicyviolation", (event) => {
      window.__cspViolations.push({
        directive: event.violatedDirective,
        blocked: event.blockedURI,
      });
    });
  });
  await page.goto(studioUrl);
  await page.locator("#username").fill(username);
  await page.locator("#password").fill(password);
  await page.locator("#kc-login").click();
  await page.waitForURL((url) => url.origin === origin);
  try {
    // The designer, not only the shell: Monaco is what forces the Studio-only policy.
    await page.getByRole("button", { name: "Create workflow" }).waitFor();
    await page.getByText("Loading...", { exact: true }).waitFor({ state: "hidden" });
    await page.getByRole("button", { name: "Create workflow" }).click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Name", exact: true }).fill("CSP probe");
    await dialog.getByRole("button", { name: "Ok", exact: true }).click();
    await page.waitForURL(/\/workflows\/definitions\/[^/]+\/edit$/);
    await page.locator(".graph-container").first().waitFor();
  } catch (error) {
    throw new Error(`Studio designer did not render. url=${page.url()} console=${JSON.stringify(consoleErrors)} pageErrors=${JSON.stringify(pageErrors)}`, { cause: error });
  }

  const policy = documents.at(-1) ?? "";
  if (!policy.includes("frame-ancestors 'none'"))
    throw new Error(`Studio document is missing the policy: ${policy}`);
  const scriptSrc = policy.split(";").find((part) => part.trim().startsWith("script-src")) ?? "";
  if (!scriptSrc.includes("'self'"))
    throw new Error(`Studio script-src must keep 'self': ${policy}`);

  const violations = await page.evaluate(() => window.__cspViolations);
  if (violations.length > 0)
    throw new Error(`CSP violations: ${JSON.stringify(violations)}`);
} finally {
  await browser.close();
}
