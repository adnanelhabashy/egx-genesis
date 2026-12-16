// #243: Partner administration screens in a real browser, offline. Sara (Admin, English)
// creates Company A with its first Partner Administrator; Amira (Partner Administrator,
// Arabic RTL) invites a Preparer, grants and revokes PartnerClerk, is refused a Studio role,
// confirms the access review and removes the Preparer. Every write carries the CSRF token.
import assert from "node:assert/strict";
import { test } from "node:test";
import { expect } from "playwright/test";
import { offlineReport, withDistServer, withOfflineBrowser } from "./offline-browser.mjs";

const partnerId = "11111111-1111-1111-1111-111111111111";
const partnerAdminId = "22222222-2222-2222-2222-222222222222";
const preparerId = "33333333-3333-3333-3333-333333333333";

function json(body, status = 200) {
  return { status, contentType: "application/json", body: JSON.stringify(body) };
}

test("Partner_admin_screens_end_to_end", { timeout: 90_000 }, async () => {
  await withDistServer(async (origin) => {
    const offline = offlineReport();
    const sara = { id: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", groups: ["egx-admins"], locale: "en" };
    const amira = { id: partnerAdminId, groups: [], locale: "ar" };
    let currentUser = sara;
    const partners = [];
    let users = [];
    const writes = [];

    await withOfflineBrowser(origin, offline, async (page) => {
        page.route("**/bff/preferences", (route) => {
          if (route.request().method() === "PUT") return route.fulfill({ status: 204 });
          return route.fulfill(json({ language: currentUser.locale }));
        });
        page.route("**/bff/csrf", (route) => route.fulfill(json({ token: "test-token" })));
        page.route("**/bff/user", (route) => route.fulfill(json({ groups: currentUser.groups })));
        page.route("**/api/notifications**", (route) => route.fulfill(json({ items: [] })));
        page.route("**/api/runtime/context", (route) => route.fulfill(json({
          applicationId: partnerId, slug: "company-a", name: "Company A", partnerMode: "external",
        })));
        page.route("**/api/runtime/pages", (route) => route.fulfill(json({ items: [] })));
        page.route("**/api/runtime/navigation", (route) => route.fulfill(json({ theme: null, menu: [], landingPage: null })));

        page.route("**/api/admin/applications", (route) => route.fulfill(json({ items: [] })));
        page.route("**/api/admin/partners", async (route) => {
          const request = route.request();
          if (request.method() === "GET") {
            if (!currentUser.groups.includes("egx-admins")) {
              return route.fulfill(json({ error: "forbidden" }, 403));
            }
            return route.fulfill(json({ items: partners }));
          }
          writes.push({ url: new URL(request.url()).pathname, method: request.method(), csrf: request.headers()["x-csrf-token"] });
          const body = JSON.parse(request.postData() ?? "{}");
          if (!body.name?.trim() || !/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(body.administratorEmail ?? "")) {
            return route.fulfill(json({ error: "invalid_partner" }, 400));
          }
          partners.push({ id: partnerId, name: body.name, administratorEmail: body.administratorEmail });
          return route.fulfill(json({
            id: partnerId,
            name: body.name,
            administrator: { id: partnerAdminId, email: body.administratorEmail },
          }, 201));
        });

        await page.route(`**/api/partners/${partnerId}/**`, async (route) => {
          const request = route.request();
          const url = new URL(request.url());
          if (currentUser.id !== partnerAdminId) {
            return route.fulfill(json({ error: "not_partner_administrator" }, 403));
          }
          const method = request.method();
          if (method !== "GET") {
            writes.push({ url: url.pathname, method, csrf: request.headers()["x-csrf-token"] });
          }
          if (url.pathname === `/api/partners/${partnerId}/users`) {
            if (method === "GET") return route.fulfill(json({ items: users }));
            const body = JSON.parse(request.postData() ?? "{}");
            users = [...users, { id: preparerId, email: body.email, roles: [], lastConfirmedAt: null }];
            return route.fulfill(json(users.at(-1), 201));
          }
          if (url.pathname === `/api/partners/${partnerId}/users/${preparerId}/roles` && method === "PUT") {
            const body = JSON.parse(request.postData() ?? "{}");
            const changed = [...(body.grant ?? []), ...(body.revoke ?? [])];
            if (changed.some((role) => ["creator", "reviewer", "admin"].includes(role.toLowerCase()))) {
              return route.fulfill(json({ error: "design_time_role" }, 400));
            }
            users = users.map((user) => ({
              ...user,
              roles: [
                ...user.roles.filter((role) => !(body.revoke ?? []).includes(role)),
                ...(body.grant ?? []),
              ],
            }));
            return route.fulfill({ status: 204 });
          }
          if (url.pathname === `/api/partners/${partnerId}/access-reviews/2026-12-14/confirm` && method === "POST") {
            users = users.map((user) => ({ ...user, lastConfirmedAt: "2026-12-14T10:00:00Z" }));
            return route.fulfill({ status: 204 });
          }
          if (url.pathname === `/api/partners/${partnerId}/users/${preparerId}` && method === "DELETE") {
            users = users.filter((user) => user.id !== preparerId);
            return route.fulfill({ status: 204 });
          }
          return route.fallback();
        });

        // A1: Sara reaches /admin/partners from the Admin nav; Create stays off until valid.
        await page.goto(`${origin}/admin`);
        await expect(page.locator("html")).toHaveAttribute("dir", "ltr");
        await page.getByRole("link", { name: "Partners", exact: true }).click();
        await expect(page).toHaveURL(`${origin}/admin/partners`);
        const createButton = page.getByRole("button", { name: "Create Partner" });
        await expect(createButton).toBeDisabled();
        await page.getByLabel("Name", { exact: true }).fill("Company A");
        await expect(createButton).toBeDisabled();
        await page.getByLabel("Administrator email").fill("not-an-email");
        await expect(createButton).toBeDisabled();
        await page.getByLabel("Administrator email").fill("amira@company-a.example");
        await expect(createButton).toBeEnabled();
        await createButton.click();
        await expect(page.getByRole("cell", { name: "amira@company-a.example" })).toBeVisible();

        // Sara is not a Partner Administrator: the Partner Users route refuses her.
        await page.getByRole("link", { name: "Company A" }).click();
        await expect(page).toHaveURL(`${origin}/admin/partners/${partnerId}`);
        await expect(page.getByRole("alert"))
          .toHaveText("You do not have permission to administer Partner Users.");
        await expect(page.locator("main").getByRole("button")).toHaveCount(0);

        // Amira administers her Partner's users in Arabic RTL.
        currentUser = amira;
        await page.goto(`${origin}/admin/partners`);
        await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
        await expect(page.getByRole("alert")).toHaveText("ليس لديك صلاحية إدارة الشركاء.");

        await page.goto(`${origin}/admin/partners/${partnerId}`);
        await expect(page.getByRole("heading", { name: "مستخدمو الشريك" })).toBeVisible();
        await expect(page.getByRole("button", { name: "دعوة" })).toBeDisabled();
        await page.getByLabel("البريد الإلكتروني").fill("preparer@company-a.example");
        await page.getByRole("button", { name: "دعوة" }).click();
        const row = page.getByRole("row", { name: /preparer@company-a\.example/ });
        await expect(row).toContainText("آخر تأكيد: أبدًا");

        await page.getByLabel("الدور").fill("PartnerClerk");
        await page.getByRole("button", { name: "منح" }).click();
        await expect(row).toContainText("PartnerClerk");
        await page.getByLabel("الدور").fill("PartnerClerk");
        await page.getByRole("button", { name: "سحب" }).click();
        await expect(row).toContainText("لا توجد أدوار");

        // A4: granting a Studio/EGX role is refused by the server and surfaced in Arabic.
        await page.getByLabel("الدور").fill("admin");
        await page.getByRole("button", { name: "منح" }).click();
        await expect(page.getByRole("alert"))
          .toHaveText("لا يمكن منح أو سحب أدوار EGX أو الاستوديو هنا.");
        await expect(row).toContainText("لا توجد أدوار");

        // A5: confirming the review updates Last confirmed.
        await page.getByLabel("بداية فترة المراجعة").fill("2026-12-14");
        await page.getByRole("button", { name: "تأكيد المراجعة" }).click();
        await expect(row.locator("time")).toHaveAttribute("datetime", "2026-12-14T10:00:00Z");
        await expect(row).not.toContainText("أبدًا");

        // A6: removing the Preparer empties the list.
        await row.getByRole("button", { name: "إزالة" }).click();
        await expect(page.getByText("لا يوجد مستخدمون للشريك.")).toBeVisible();

        // Language switch keeps the route and turns the labels English LTR.
        await page.getByRole("button", { name: /اللغة/ }).click();
        await page.getByRole("menuitemradio", { name: /English/ }).click();
        await expect(page.locator("html")).toHaveAttribute("dir", "ltr");
        await expect(page.getByRole("button", { name: "Invite" })).toBeVisible();
    });

    assert.deepEqual(offline.externalRequests, [], "external network was attempted");
    assert.deepEqual(offline.pageErrors, [], "a page error was thrown");
    const unexpected = offline.sameOriginFailures.filter((failure) =>
      !failure.url.endsWith("/favicon.ico")
      && !(failure.status === 403 && failure.url.endsWith("/users"))
      && !(failure.status === 400 && failure.url.endsWith("/roles")));
    assert.deepEqual(unexpected, [], "an unexpected same-origin request failed");
    assert.equal(offline.sameOriginFailures.filter((failure) => failure.status === 400).length, 1);
    assert.equal(writes.length, 7);
    for (const write of writes) assert.equal(write.csrf, "test-token", `missing CSRF on ${write.url}`);
  });
});
