// #177: the Runtime shell in a real browser, with two users and the internet blocked. Both
// users share one in-memory API: A claims and completes the task, B sees an empty queue
// afterwards. The completion body carries only the writable field, and the home reaches
// every screen by link (no URL typing).
import assert from "node:assert/strict";
import { test } from "node:test";
import { expect } from "playwright/test";
import { offlineReport, withDistServer, withOfflineBrowsers } from "./offline-browser.mjs";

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
  page.route("**/api/runtime/context", (route) => route.fulfill(json({
    applicationId, slug: "hr", name: "HR", partnerMode: "internal",
  })));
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
    const match = /^\/api\/tasks\/([^/]+)(?:\/(claim|release|complete|save|reassign))?$/.exec(url.pathname);
    if (!match) return route.fallback();
    const action = match[2];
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
      await first.getByRole("link", { name: "مهامي" }).click();
      await expect(first).toHaveURL(`${origin}/tasks`);
      await first.getByRole("link", { name: "Review disclosure" }).waitFor();

      // The queued task is claimed; the row now shows the claim.
      await first.getByRole("button", { name: "خذ المهمة" }).click();
      await expect(first.getByRole("cell", { name: "مُستلمة" })).toBeVisible();

      // Open it: the read-only amount is disabled, the decision note is writable.
      await first.getByRole("link", { name: "Review disclosure" }).click();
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
