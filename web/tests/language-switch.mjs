import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium, expect } from "playwright/test";
import { withDistServer } from "./offline-browser.mjs";

const schema = {
  display: "form",
  entity: "Disclosure",
  components: [
    { type: "textfield", key: "name", label: "Name", input: true },
    { type: "button", key: "submit", label: "Submit", action: "submit" },
  ],
};

test("Language_switch_keeps_state", async (t) => {
  await withDistServer(async (origin) => {
    const browser = await chromium.launch();
    t.after(() => browser.close());

    await t.test("Runtime keeps unsaved input and URL without reload", async () => {
      const page = await browser.newPage({ locale: "en-US" });
      const savedLanguages = [];
      await page.route("**/bff/preferences", (route) => {
        if (route.request().method() === "PUT") {
          savedLanguages.push(JSON.parse(route.request().postData() ?? "{}").language);
          return route.fulfill({ status: 204 });
        }
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ language: "en" }),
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

      await page.goto(`${origin}/runtime.html`);
      await page.locator(".egx-renderer input").first().waitFor();
      await expect(page.locator("html")).toHaveAttribute("lang", "en");
      await expect(page.locator("html")).toHaveAttribute("dir", "ltr");
      await page.locator(".egx-renderer input").first().fill("Unsaved disclosure");

      await page.getByRole("button", { name: "Language" }).click();
      await page.getByRole("menuitemradio", { name: /العربية/ }).click();
      await expect(page.locator("html")).toHaveAttribute("lang", "ar");
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
      await expect(page.locator(".form-area")).toHaveAttribute("dir", "rtl");
      await expect(page.locator(".form-area")).toHaveAttribute("lang", "ar");
      await expect(page.locator(".egx-renderer input").first()).toHaveValue("Unsaved disclosure");
      assert.equal(new URL(page.url()).pathname, "/runtime.html");
      await expect.poll(() => savedLanguages).toEqual(["ar"]); // the PUT may land after the DOM change

      await page.getByRole("button", { name: "اللغة" }).click();
      await page.getByRole("menuitemradio", { name: /English/ }).click();
      await expect(page.locator("html")).toHaveAttribute("lang", "en");
      await expect(page.locator(".egx-renderer input").first()).toHaveValue("Unsaved disclosure");
      await expect.poll(() => savedLanguages).toEqual(["ar", "en"]); // the PUT may land after the DOM change
      await page.close();
    });

    await t.test("Studio keeps unsaved Entity and URL without reload", async () => {
      const page = await browser.newPage({ locale: "en-US" });
      await page.route("**/bff/preferences", (route) => route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ language: "en" }),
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
        ] }),
      }));
      await page.route("**/api/design/applications/disclosure/definitions/Form/main", (route) => route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ content: JSON.stringify(schema), revision: 1, canEdit: true }),
      }));
      await page.route(/\/api\/design\/applications\/disclosure\/plugins\?kind=FormComponent$/, (route) => route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ keys: [] }),
      }));

      await page.goto(`${origin}/studio.html?application=disclosure`);
      await page.getByRole("link", { name: "Form · main" }).click();
      await page.locator(".egx-builder").waitFor();
      await page.getByLabel("Entity").fill("DraftEntity");

      await page.getByRole("button", { name: "Language" }).click();
      await page.getByRole("menuitemradio", { name: /العربية/ }).click();
      await expect(page.locator("html")).toHaveAttribute("lang", "ar");
      await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
      await expect(page.locator(".form-area")).toHaveAttribute("dir", "rtl");
      await expect(page.getByRole("button", { name: "حفظ المسودة" })).toBeVisible();
      await expect(page.getByLabel("الكيان")).toHaveValue("DraftEntity");
      assert.equal(new URL(page.url()).pathname, "/studio/disclosure/form/main");
      await page.close();
    });
  });
});
