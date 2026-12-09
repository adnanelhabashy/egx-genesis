import { readFileSync } from "node:fs";
import { chromium, expect } from "playwright/test";

const { studioUrl, username, password } = JSON.parse(readFileSync(0, "utf8"));
const browser = await chromium.launch({
  args: ["--host-resolver-rules=MAP *.egx.test 127.0.0.1"],
});
try {
  const page = await browser.newPage({ ignoreHTTPSErrors: true });
  page.setDefaultTimeout(15_000);
  page.on("pageerror", (error) => console.error(error.message));
  page.on("console", (message) => {
    if (message.type() === "error") console.error(`browser: ${message.text()}`);
  });
  page.on("requestfailed", (request) => console.error(`request failed: ${request.method()} ${request.url()}`));
  page.on("response", (response) => {
    if (response.status() >= 400) console.error(`HTTP ${response.status()}: ${response.url()}`);
  });
  await page.goto(studioUrl);
  await page.locator("#username").fill(username);
  await page.locator("#password").fill(password);
  await page.locator("#kc-login").click();
  await page.waitForURL(studioUrl);

  const createWorkflow = page.getByRole("button", { name: "Create workflow" });
  await createWorkflow.waitFor();
  await expect(page.getByText("Loading...", { exact: true })).toBeHidden();
  await createWorkflow.click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("textbox", { name: "Name", exact: true }).fill("Disclosure designer");
  await dialog.getByRole("button", { name: "Ok", exact: true }).click();
  await page.waitForURL(/\/workflows\/definitions\/[^/]+\/edit$/);
  const definitionId = new URL(page.url()).pathname.split("/").at(-2);

  await page.getByText("Console", { exact: true }).click();
  const activity = page.locator("[draggable=true]").filter({ hasText: "Write Line" });
  await activity.dragTo(page.locator(".graph-container.x6-graph"));
  await expect(page.locator(".x6-node").filter({ hasText: "Write Line" })).toBeVisible();
  await page.locator(".elsa-toolbar-icon button").click();
  await expect(page.getByText("Workflow saved", { exact: true })).toBeVisible();
  console.log(definitionId);
} finally {
  await browser.close();
}
