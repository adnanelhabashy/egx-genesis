// #85: Partner Disclosure flow from the internet in a real offline browser.
// Admin marks Disclosure External, creates Partner A and invites Preparer A; Creator builds the
// Disclosure workflow with a Submission Point and Update Record status steps; then Preparer A
// signs in with Keycloak TOTP MFA under withOfflineBrowser, submits a Disclosure (Submission 1),
// sees Submitted + Receipt #1 at "/", receives a Return with returnNote from Examiner L1, and
// resubmits to verify Submission 2 in Receipt #2.
import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { chromium, expect } from "playwright/test";
import { offlineReport, withOfflineBrowser } from "./offline-browser.mjs";

const rawStack = process.env.EGX_DISCLOSURE_STACK
  || (!process.env.EGX_GATEWAY_URL ? readFileSync(0, "utf8") : "");
const config = rawStack.trim() ? JSON.parse(rawStack) : {};

const gatewayUrl = process.env.EGX_GATEWAY_URL ?? config.runtimeUrl ?? "http://127.0.0.1:8080";
const platformOrigin = config.studioUrl ? new URL(config.studioUrl).origin : null;
const keycloakUrl = (config.keycloakUrl ?? process.env.KEYCLOAK_URL ?? "http://127.0.0.1:8080").replace(/\/+$/, "");
const realm = config.realm ?? process.env.KEYCLOAK_REALM ?? "egx-genesis";

const ENTITY = "Disclosure";
const ROLES = { preparer: "Preparer", l1: "ExaminerL1", workflow: "Workflow" };
const TASKS = { submit: "تقديم الإفصاح", l1: "مراجعة المستوى الأول" };
const TITLE = "إفصاح الشريك الأول";
const RETURN_NOTE = "يرجى إرفاق محضر مجلس الإدارة";

const seeded = {
  creator: { username: "amira.hassan", password: "amira-dev-only" },
  reviewer: { username: "sara.adel", password: "sara-dev-only" },
  examinerL1: config.users?.examinerL1 ?? { username: "disclosure.examiner1", password: "examiner1-dev-only" },
};

function escapeRegExp(value) {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function base32Decode(value) {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = 0;
  let buffer = 0;
  const out = [];
  for (const ch of value.replace(/=+$/, "").toUpperCase()) {
    if (/\s/.test(ch)) continue;
    const index = alphabet.indexOf(ch);
    if (index < 0) throw new Error(`Invalid base32 character "${ch}"`);
    buffer = (buffer << 5) | index;
    bits += 5;
    if (bits >= 8) {
      bits -= 8;
      out.push((buffer >> bits) & 0xff);
    }
  }
  return Buffer.from(out);
}

// RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30-second window) for Keycloak Partner MFA.
function totpCode(key) {
  const counter = BigInt(Math.floor(Date.now() / 1000 / 30));
  const msg = Buffer.alloc(8);
  msg.writeBigUInt64BE(counter);
  const digest = createHmac("sha1", key).update(msg).digest();
  const offset = digest[digest.length - 1] & 0x0f;
  const binary = ((digest[offset] & 0x7f) << 24)
    | (digest[offset + 1] << 16)
    | (digest[offset + 2] << 8)
    | digest[offset + 3];
  return String(binary % 1_000_000).padStart(6, "0");
}

async function signIn(page, origin, returnPath, user, mfaState = null) {
  const mustPrompt = Boolean(mfaState?.key) || Boolean(process.env.EGX_MFA_SECRET);
  await page.goto(`${origin}/bff/login?returnUrl=${encodeURIComponent(returnPath)}`);
  const deadline = Date.now() + 45_000;
  let otpPrompted = false;
  while (Date.now() < deadline) {
    if (page.url().startsWith(`${origin}/`)) break;
    const usernameInput = page.locator("#username");
    const passwordInput = page.locator("#password");
    const usernameVisible = await usernameInput.isVisible().catch(() => false);
    const passwordVisible = await passwordInput.isVisible().catch(() => false);
    if (passwordVisible) {
      if (usernameVisible) await usernameInput.fill(user.username);
      await passwordInput.fill(user.password);
      await page.locator("#kc-login, button[type='submit'], input[type='submit']").first().click();
    } else if (await page.locator('input[name="totp"]').isVisible().catch(() => false)) {
      const enrolled = await page.locator('input[name="totpSecret"]').inputValue().catch(() => "");
      if (enrolled) {
        mfaState.key = Buffer.from(enrolled.replace(/\s+/g, ""), "utf8");
      } else {
        otpPrompted = true;
        if (!mfaState?.key && process.env.EGX_MFA_SECRET) {
          mfaState.key = base32Decode(process.env.EGX_MFA_SECRET);
        }
      }
      const code = mfaState?.key ? totpCode(mfaState.key) : (process.env.EGX_MFA_CODE ?? "");
      assert.ok(code, "Partner MFA TOTP secret or EGX_MFA_CODE is required");
      await page.locator('input[name="totp"]').fill(code);
      const label = page.locator('input[name="userLabel"]');
      if (await label.count()) await label.fill("egx-partner-test");
      const saveBtn = page.locator("#saveTOTPBtn, #kc-login, button[type='submit'], input[type='submit']").first();
      await saveBtn.click();
    } else if (await page.locator('input[name="otp"]').isVisible().catch(() => false)) {
      otpPrompted = true;
      const key = mfaState?.key ?? (process.env.EGX_MFA_SECRET ? base32Decode(process.env.EGX_MFA_SECRET) : null);
      const code = key ? totpCode(key) : (process.env.EGX_MFA_CODE ?? "");
      assert.ok(code, "Partner OTP code is required");
      await page.locator('input[name="otp"]').fill(code);
      await page.locator("#kc-login, button[type='submit'], input[type='submit']").first().click();
    } else {
      await page.waitForTimeout(250);
    }
    await page.waitForURL((url) => url.origin === origin || url.pathname.includes("/realms/"), { timeout: 10_000 })
      .catch(() => {});
  }
  await page.waitForURL((url) => url.origin === origin, { timeout: 10_000 }).catch(async (error) => {
    const snippet = await page.locator("body").innerText().catch(() => "");
    throw new Error(`${error.message} at ${page.url()} (${JSON.stringify(snippet.slice(0, 400))})`);
  });
  if (mustPrompt && !otpPrompted) {
    throw new Error("Partner User has already enrolled TOTP; login must ask for a code.");
  }
}

async function apiJson(page, path, method = "GET", body = undefined) {
  return page.evaluate(async ({ path: p, method: m, body: b }) => {
    const headers = {};
    if (m !== "GET") {
      const csrf = await (await fetch("/bff/csrf", { credentials: "same-origin" })).json();
      headers["X-CSRF-Token"] = csrf.token;
    }
    if (b !== undefined) headers["Content-Type"] = "application/json";
    const response = await fetch(p, {
      method: m,
      credentials: "same-origin",
      headers,
      body: b !== undefined ? JSON.stringify(b) : undefined,
    });
    const text = await response.text();
    let json = null;
    try { json = text ? JSON.parse(text) : null; } catch { json = null; }
    return { status: response.status, ok: response.ok, text, json };
  }, { path, method, body });
}

async function keycloakAdminToken() {
  const response = await fetch(`${keycloakUrl}/realms/master/protocol/openid-connect/token`, {
    method: "POST",
    body: new URLSearchParams({
      grant_type: "password",
      client_id: "admin-cli",
      username: "admin",
      password: process.env.KEYCLOAK_ADMIN_PASSWORD ?? "admin-dev-only",
    }),
  });
  assert.ok(response.ok, `Keycloak master token failed: ${response.status}`);
  return (await response.json()).access_token;
}

async function setKeycloakPassword(userId, password, partnerId, name) {
  const token = await keycloakAdminToken();
  const headers = { authorization: `Bearer ${token}`, "content-type": "application/json" };
  const userResp = await fetch(`${keycloakUrl}/admin/realms/${realm}/users/${encodeURIComponent(userId)}`, { headers });
  assert.ok(userResp.ok, `Keycloak user lookup failed: ${userResp.status}`);
  const existing = await userResp.json();
  const update = await fetch(`${keycloakUrl}/admin/realms/${realm}/users/${encodeURIComponent(userId)}`, {
    method: "PUT",
    headers,
    body: JSON.stringify({
      ...existing,
      firstName: existing.firstName || name.first,
      lastName: existing.lastName || name.last,
      emailVerified: true,
      enabled: true,
      attributes: { ...(existing.attributes ?? {}), partner_id: [partnerId] },
      requiredActions: ["CONFIGURE_TOTP"],
    }),
  });
  assert.ok(update.ok, `Keycloak user enable failed: ${update.status}`);
  const reset = await fetch(
    `${keycloakUrl}/admin/realms/${realm}/users/${encodeURIComponent(userId)}/reset-password`,
    { method: "PUT", headers, body: JSON.stringify({ type: "password", value: password, temporary: false }) },
  );
  assert.ok(reset.ok, `Keycloak password reset failed: ${reset.status}`);
}

async function pickDirectoryUser(page, username) {
  await page.getByLabel("Search users and groups").fill(username);
  await page.getByRole("button", { name: new RegExp(escapeRegExp(username)) }).first().click();
  await expect(page.getByText(/^Selected: /)).toBeVisible();
}

async function grantMembership(page, username, options = {}) {
  await pickDirectoryUser(page, username);
  if (options.creator) await page.getByLabel("Creator", { exact: true }).check();
  const [response] = await Promise.all([
    page.waitForResponse((res) => res.url().includes("/memberships/") && res.request().method() === "PUT"),
    page.getByRole("button", { name: "Grant", exact: true }).click(),
  ]);
  assert.ok(response.ok(), `Membership grant failed: ${response.status()}`);
}

function literal(typeName, value) {
  return { typeName, expression: { type: "Literal", value } };
}

function buildWorkflowSpecs(elsa) {
  const custom = { canStartWorkflow: false, runAsynchronously: false };
  const makeTask = (id, name, form, outcomes, { rule, role, submission }) => ({
    id,
    name,
    type: "EgxGenesis.Modules.Workflows.HumanTaskActivity",
    version: 1,
    taskName: literal("String", name),
    formKey: literal("String", form),
    allowedOutcomes: literal("String[]", elsa ? JSON.stringify(outcomes) : outcomes),
    ...(rule ? { assignmentRule: literal("String", rule) } : { assignmentRole: literal("String", role) }),
    ...(submission ? { isSubmissionPoint: literal("Boolean", true) } : {}),
    ...(elsa ? {
      nodeId: null,
      metadata: {},
      outcome: { typeName: "String", memoryReference: {} },
      recordId: null,
      assigneeId: null,
      completedAt: { typeName: "DateTimeOffset", memoryReference: {} },
      completedBy: { typeName: "Guid", memoryReference: {} },
      customProperties: custom,
    } : {}),
  });
  const makeUpdate = (id, statusValue) => ({
    id,
    name: `Set ${statusValue}`,
    type: "EgxGenesis.Modules.Workflows.UpdateRecordActivity",
    version: 1,
    entity: literal("String", ENTITY),
    data: literal("Object", { status: JSON.stringify({ lit: { t: "string", v: statusValue } }) }),
    ...(elsa ? { nodeId: null, metadata: {}, customProperties: custom } : {}),
  });
  const activities = [
    makeTask("submit", TASKS.submit, "disclosure.submit", ["Submit"], { rule: "requester", submission: true }),
    makeUpdate("markSubmitted", "Submitted"),
    makeTask("l1", TASKS.l1, "disclosure.reviewL1", ["Accept", "Return"], { role: ROLES.l1, submission: false }),
    makeUpdate("markReturned", "Returned"),
    { id: "end", name: "Done", type: "Elsa.Finish", version: 1, ...(elsa ? { nodeId: null, metadata: {}, customProperties: custom } : {}) },
    // Every step has an inbound arrow, so the flowchart must say where it starts (#526).
    { id: "start", name: "Start", type: "Elsa.Start", version: 1, ...(elsa ? { nodeId: null, metadata: {}, customProperties: custom } : {}) },
  ];
  const wiring = [
    ["start", "Done", "submit"],
    ["submit", "Submit", "markSubmitted"],
    ["markSubmitted", "Done", "l1"],
    ["l1", "Accept", "end"],
    ["l1", "Return", "markReturned"],
    ["markReturned", "Done", "submit"],
  ];
  const connections = wiring.map(([from, port, to]) => ({
    source: { activity: from, port },
    target: { activity: to },
    ...(elsa ? { vertices: [] } : {}),
  }));
  return { activities, connections };
}

async function openAndWriteElsaWorkflow(page, elsaUrl) {
  await page.goto(elsaUrl);
  if (new URL(page.url()).origin !== new URL(elsaUrl).origin) {
    if (await page.locator("#username").count()) {
      await page.locator("#username").fill(seeded.creator.username);
      await page.locator("#password").fill(seeded.creator.password);
      await page.locator("#kc-login").click();
    }
    await page.waitForURL((url) => url.origin === new URL(elsaUrl).origin, { timeout: 30_000 });
  }
  const trigger = page.getByRole("button", { name: /create workflow/i });
  await trigger.waitFor();
  const deadline = Date.now() + 60_000;
  let workflowDefinitionId = null;
  while (Date.now() < deadline) {
    if (/\/workflows\/definitions\/[^/]+\/edit$/.test(new URL(page.url()).pathname)) {
      workflowDefinitionId = new URL(page.url()).pathname.split("/").at(-2);
      break;
    }
    const openDialog = page.locator(".mud-dialog, [role='dialog']").filter({ has: page.locator("input") }).last();
    const input = openDialog.locator("input:not([type='hidden']):visible").first();
    if (!(await input.isVisible().catch(() => false))) {
      await trigger.click({ timeout: 4_000 }).catch(() => {});
      await page.waitForTimeout(600);
      continue;
    }
    if ((await input.inputValue().catch(() => "")) !== "Disclosure") {
      await input.fill("Disclosure").catch(() => {});
      await input.press("Tab").catch(() => {});
      await page.waitForTimeout(300);
    }
    const confirm = openDialog.getByRole("button", { name: /^(ok|create|confirm)$/i }).last();
    const fallback = openDialog.locator("button.mud-button-text-primary, button.mud-button-filled-primary").last();
    const button = (await confirm.count()) ? confirm : fallback;
    await button.click({ force: true, timeout: 4_000 }).catch(() => {});
    await page.waitForTimeout(500);
  }
  assert.ok(workflowDefinitionId, `Elsa Studio did not open new workflow editor (url=${page.url()})`);

  const codeTab = page.getByRole("tab", { name: /code view/i });
  await codeTab.waitFor();
  for (let i = 0; i < 15; i++) {
    const text = await page.evaluate(() => (globalThis.monaco?.editor?.getModels?.() ?? []).at(-1)?.getValue() ?? "");
    if (text.includes('"DefinitionId"')) {
      const current = JSON.parse(text);
      const { activities, connections } = buildWorkflowSpecs(true);
      const next = {
        ...current,
        Name: "Disclosure",
        Root: { ...current.Root, activities, connections },
      };
      await page.evaluate((value) => {
        const models = globalThis.monaco.editor.getModels();
        (models.find((m) => m.getValue().includes('"DefinitionId"')) ?? models.at(-1)).setValue(value);
      }, JSON.stringify(next, null, 2));
      await page.waitForTimeout(600);
      await page.locator('button[label="Apply"]').click();
      await page.waitForTimeout(1_000);
      return workflowDefinitionId;
    }
    await codeTab.click({ timeout: 3_000 }).catch(() => {});
    await page.waitForTimeout(400);
  }
  throw new Error("Elsa Code View did not open");
}

async function provisionPartnerStack(browser) {
  const ctx = await browser.newContext({ ignoreHTTPSErrors: true, locale: "en-US" });
  const adminPage = await ctx.newPage();
  adminPage.setDefaultTimeout(20_000);
  await signIn(adminPage, platformOrigin, "/admin", seeded.reviewer);

  const existingApps = await apiJson(adminPage, "/api/admin/applications");
  assert.ok(existingApps.ok);
  const items = existingApps.json?.items ?? existingApps.json ?? [];
  const app = items.some((entry) => entry.slug === "disclosure") ? "partner-disclosure" : "disclosure";

  const created = await apiJson(adminPage, "/api/admin/applications", "POST", { slug: app, name: "Partner Disclosure" });
  assert.equal(created.status, 201, `Create application failed: ${created.text}`);
  const ext = await apiJson(adminPage, `/api/admin/applications/${app}/external`, "PUT", { external: true });
  assert.equal(ext.status, 204, `Set External failed: ${ext.text}`);

  const runId = Date.now().toString(36);
  const partnerEmail = `admin.${runId}@partner-a.example`;
  const partnerCreated = await apiJson(adminPage, "/api/admin/partners", "POST", {
    name: `Partner A ${runId}`,
    administratorEmail: partnerEmail,
  });
  assert.equal(partnerCreated.status, 201, `Create Partner A failed: ${partnerCreated.text}`);
  const partnerId = partnerCreated.json.id;
  const partnerAdminId = partnerCreated.json.administrator.id;
  const partnerAdminPass = "partner-admin-dev-only";
  await setKeycloakPassword(partnerAdminId, partnerAdminPass, partnerId, { first: "Partner", last: "Admin" });

  // Partner Admin signs in with MFA and invites Preparer A.
  const partnerCtx = await browser.newContext({ ignoreHTTPSErrors: true, locale: "en-US" });
  const partnerAdminPage = await partnerCtx.newPage();
  partnerAdminPage.setDefaultTimeout(20_000);
  const runtimeTemplate = new URL(gatewayUrl);
  runtimeTemplate.hostname = runtimeTemplate.hostname.replace(/^[^.]+/, app);
  const runtimeOrigin = runtimeTemplate.origin;

  await signIn(partnerAdminPage, runtimeOrigin, "/runtime.html",
    { username: partnerEmail, password: partnerAdminPass }, { key: null });
  const preparerEmail = `preparer.${runId}@partner-a.example`;
  const invited = await apiJson(partnerAdminPage, `/api/partners/${partnerId}/users`, "POST", { email: preparerEmail });
  assert.equal(invited.status, 201, `Invite Preparer A failed: ${invited.text}`);
  const preparerId = invited.json.id;
  const preparerPass = "partner-preparer-dev-only";
  await setKeycloakPassword(preparerId, preparerPass, partnerId, { first: "Partner", last: "Preparer" });
  await partnerCtx.close();

  await adminPage.goto(`${platformOrigin}/admin`);
  await adminPage.getByRole("row", { name: new RegExp(escapeRegExp(app)) }).getByRole("button", { name: "Manage" }).click();
  await adminPage.getByRole("heading", { name: app, exact: true }).waitFor();
  await grantMembership(adminPage, seeded.creator.username, { creator: true });
  await grantMembership(adminPage, seeded.examinerL1.username);
  await grantMembership(adminPage, preparerEmail);

  const creatorCtx = await browser.newContext({ ignoreHTTPSErrors: true, locale: "en-US" });
  const creatorPage = await creatorCtx.newPage();
  creatorPage.setDefaultTimeout(20_000);
  await signIn(creatorPage, platformOrigin, `/studio/${app}`, seeded.creator);

  const saveDef = async (kind, key, content, expectedRevision = 0) => {
    const res = await apiJson(creatorPage,
      `/api/design/applications/${app}/definitions/${kind}/${encodeURIComponent(key)}`,
      "PUT", { expectedRevision, content: JSON.stringify(content) });
    assert.ok(res.ok, `Save ${kind}/${key} failed: ${res.status} ${res.text}`);
  };

  await saveDef("DataModel", ENTITY, {
    fields: [
      { name: "reference", type: "string" },
      { name: "title", type: "string", required: true },
      { name: "amount", type: "decimal", precision: 18, scale: 2 },
      { name: "reason", type: "string" },
      { name: "eventDate", type: "date" },
      { name: "examinerNotes", type: "string" },
      { name: "submittedAt", type: "datetime" },
      { name: "status", type: "string" },
      { name: "returnNote", type: "string" },
      { name: "urgent", type: "boolean" },
    ],
  });

  const baseComponents = [
    { type: "textfield", input: true, key: "title", label: "العنوان", validate: { required: true } },
    { type: "number", input: true, key: "amount", label: "المبلغ" },
    { type: "textarea", input: true, key: "reason", label: "السبب" },
    { type: "day", input: true, key: "eventDate", label: "تاريخ الحدث" },
    { type: "checkbox", input: true, key: "urgent", label: "عاجل" },
  ];
  await saveDef("Form", "disclosure.submit", { entity: ENTITY, display: "form", components: baseComponents });
  await saveDef("Form", "disclosure.reviewL1", {
    entity: ENTITY,
    display: "form",
    components: [
      ...baseComponents,
      { type: "textarea", input: true, key: "returnNote", label: "ملاحظة الإرجاع" },
      { type: "textarea", input: true, key: "examinerNotes", label: "ملاحظات الممتحن" },
    ],
  });

  await creatorPage.goto(`${platformOrigin}/studio/${app}`);
  const workflowLink = creatorPage.getByRole("link", { name: "Workflow designer" });
  await workflowLink.waitFor();
  await expect.poll(() => workflowLink.getAttribute("href")).toMatch(/^https:\/\//);
  const elsaUrl = (await workflowLink.getAttribute("href")).replace(/\/+$/, "");
  const workflowDefinitionId = await openAndWriteElsaWorkflow(creatorPage, elsaUrl);
  await creatorPage.goto(`${platformOrigin}/studio/${app}`);

  const { activities, connections } = buildWorkflowSpecs(false);
  // Saving in the designer also writes the platform Draft. Wait until that Draft has every step,
  // then save over its revision; a save still on its way would otherwise win or cause a conflict.
  let designerDraft;
  await expect.poll(async () => {
    designerDraft = await apiJson(creatorPage,
      `/api/design/applications/${app}/definitions/Workflow/${encodeURIComponent(workflowDefinitionId)}`);
    const saved = designerDraft.ok ? JSON.parse(designerDraft.json.content).root?.activities ?? [] : [];
    return activities.every(({ id }) => saved.some((step) => step.id === id));
  }, { message: "The designer's save did not reach the platform Draft", timeout: 20_000 }).toBe(true);
  await saveDef("Workflow", workflowDefinitionId, {
    type: "Elsa.Flowchart", version: 1, name: "Disclosure", variables: [], activities, connections,
  }, designerDraft.json.revision);

  const baseFields = ["reference", "title", "amount", "reason", "eventDate", "submittedAt", "status", "returnNote", "urgent"];
  const perm = (action, field = "") => ({ action, entity: ENTITY, field });
  await saveDef("RolePermissions", ROLES.preparer, {
    permissions: [
      { action: "view", entity: "Form" },
      { action: "start", entity: "Workflow", field: workflowDefinitionId },
      perm("read"),
      perm("create"),
      perm("write"),
      ...baseFields.map((field) => perm("read", field)),
      ...["title", "amount", "reason", "eventDate", "urgent"].map((field) => perm("write", field)),
    ],
  });
  await saveDef("RolePermissions", ROLES.l1, {
    permissions: [
      { action: "view", entity: "Form" },
      perm("read"),
      perm("write"),
      ...[...baseFields, "examinerNotes"].flatMap((field) => [perm("read", field), perm("write", field)]),
    ],
  });
  await saveDef("RolePermissions", ROLES.workflow, {
    permissions: [
      { ...perm("read"), grantee: `workflow:${workflowDefinitionId}` },
      { ...perm("write"), grantee: `workflow:${workflowDefinitionId}` },
      { ...perm("read", "status"), grantee: `workflow:${workflowDefinitionId}` },
      { ...perm("write", "status"), grantee: `workflow:${workflowDefinitionId}` },
    ],
  });
  await saveDef("EntryPoint", "submit", {
    formKey: "disclosure.submit", workflowKey: workflowDefinitionId, recordEntity: ENTITY,
  });

  await creatorPage.goto(`${platformOrigin}/review?application=${app}`);
  await creatorPage.getByRole("button", { name: "Submit for review", exact: true }).click();
  await expect(creatorPage.getByText("Draft submitted for review.", { exact: true })).toBeVisible();
  await creatorCtx.close();

  await adminPage.goto(`${platformOrigin}/review?application=${app}`);
  await adminPage.getByRole("button", { name: "Publish", exact: true }).click();
  await expect(adminPage.getByText(/Release 1 published\./)).toBeVisible({ timeout: 30_000 });

  const token = await keycloakAdminToken();
  const l1Lookup = await fetch(
    `${keycloakUrl}/admin/realms/${realm}/users?username=${encodeURIComponent(seeded.examinerL1.username)}&exact=true`,
    { headers: { authorization: `Bearer ${token}` } },
  );
  assert.ok(l1Lookup.ok);
  const examinerL1Id = (await l1Lookup.json())[0]?.id;
  assert.ok(examinerL1Id, "Missing Examiner L1 Keycloak user");

  for (const [role, targetId] of [[ROLES.preparer, preparerId], [ROLES.l1, examinerL1Id]]) {
    const granted = await apiJson(adminPage,
      `/api/admin/applications/${app}/roles/${encodeURIComponent(role)}/grants/user/${encodeURIComponent(targetId)}`, "PUT");
    assert.ok(granted.ok, `Grant ${role} failed: ${granted.status}`);
  }
  await ctx.close();

  return {
    app,
    runtimeOrigin,
    preparer: { username: preparerEmail, password: preparerPass },
    examinerL1: seeded.examinerL1,
  };
}

async function openTask(page, runtimeOrigin, name) {
  const deadline = Date.now() + 45_000;
  while (Date.now() < deadline) {
    await Promise.all([
      page.waitForResponse((res) => new URL(res.url()).pathname === "/api/tasks" && res.request().method() === "GET"),
      page.goto(`${runtimeOrigin}/tasks`),
    ]);
    const row = page.getByRole("row", { name: new RegExp(escapeRegExp(name)) }).first();
    await row.waitFor({ state: "visible", timeout: 2_000 }).catch(() => {});
    if (await row.count()) {
      const claim = row.getByRole("button", { name: /Claim|خذ المهمة/ });
      if (await claim.count()) await claim.click();
      else await (await row.locator("a").count() ? row.locator("a").first() : row).click();
      await page.locator("#task-title").waitFor({ timeout: 10_000 });
      return;
    }
    await page.waitForTimeout(500);
  }
  const tasks = await page.evaluate(async () => (await fetch("/api/tasks")).text()).catch(() => "");
  throw new Error(`Task "${name}" did not open (tasks=${tasks.slice(0, 400)})`);
}

async function completeTask(page, outcome) {
  const [response] = await Promise.all([
    page.waitForResponse((res) => /\/api\/tasks\/[^/]+\/complete$/.test(new URL(res.url()).pathname)
      && res.request().method() === "POST"),
    page.getByRole("button", { name: outcome, exact: true }).click(),
  ]);
  assert.ok(response.ok(), `Complete ${outcome} failed: ${response.status()}`);
}

async function waitForDisclosureStatus(page, runtimeOrigin, title, statusText) {
  const row = page.getByRole("row", { name: new RegExp(escapeRegExp(title)) });
  await expect.poll(async () => {
    await page.goto(`${runtimeOrigin}/`);
    return (await row.innerText().catch(() => "")) ?? "";
  }, { timeout: 25_000 }).toContain(statusText);
  return row;
}

test("Partner_disclosure_flow", { timeout: 240_000 }, async () => {
  const setupBrowser = await chromium.launch({
    args: ["--host-resolver-rules=MAP *.egx.test 127.0.0.1, MAP *.dev.localhost 127.0.0.1"],
  });
  let env;
  try {
    env = platformOrigin
      ? await provisionPartnerStack(setupBrowser)
      : {
          app: process.env.EGX_APP_SLUG ?? "disclosure",
          runtimeOrigin: new URL(gatewayUrl).origin,
          preparer: { username: process.env.EGX_PARTNER_USER, password: process.env.EGX_PARTNER_PASSWORD },
          examinerL1: { username: process.env.EGX_EXAMINER_USER, password: process.env.EGX_EXAMINER_PASSWORD },
        };

    const offline = offlineReport();
    const mfaState = { key: null };
    const allowedOrigin = env.runtimeOrigin;
    const keycloakHost = new URL(keycloakUrl).host;

    try {
    await withOfflineBrowser(allowedOrigin, offline, async (partnerPage) => {
      partnerPage.setDefaultTimeout(25_000);
      await signIn(partnerPage, env.runtimeOrigin, "/", env.preparer, mfaState);
      await partnerPage.goto(`${env.runtimeOrigin}/`);
      await expect(partnerPage.getByText(/No Disclosures yet\.|لا توجد إفصاحات بعد\./)).toBeVisible();

      // Start Disclosure & submit Submission 1.
      await partnerPage.getByRole("button", { name: "submit", exact: true }).click();
      await partnerPage.locator(".formio-component-title input").fill(TITLE);
      await partnerPage.locator(".formio-component-amount input").fill("1250.50");
      await partnerPage.locator(".formio-component-reason textarea").fill("Initial disclosure");
      const eventComponent = partnerPage.locator(".formio-component-eventDate").first();
      await eventComponent.locator('[ref="day"]').fill("18");
      await eventComponent.locator('[ref="month"]').selectOption("12");
      await eventComponent.locator('[ref="year"]').fill("2026");

      const [started] = await Promise.all([
        partnerPage.waitForResponse((res) => res.url().includes("/api/runtime/entry-points/") && res.request().method() === "POST"),
        partnerPage.getByRole("button", { name: /Start|ابدأ/ }).click(),
      ]);
      assert.ok(started.ok());
      const { recordId } = await started.json();

      await openTask(partnerPage, env.runtimeOrigin, TASKS.submit);
      await completeTask(partnerPage, "Submit");

      // My Disclosures lists Submitted + Receipt #1 without fetching again.
      const row = await waitForDisclosureStatus(partnerPage, env.runtimeOrigin, TITLE, "Submitted");
      await expect(row.locator(`a[href="/records/${ENTITY}/${recordId}"]`)).toBeVisible();

      let extraRequests = 0;
      const counter = (req) => {
        if (new URL(req.url()).pathname.startsWith("/api/")) extraRequests += 1;
      };
      partnerPage.on("request", counter);
      await row.getByRole("button", { name: /Receipt #1|الإيصال #1/ }).click();
      const dialog = partnerPage.getByRole("dialog");
      await expect(dialog).toBeVisible();
      await expect(dialog).toContainText("#1");
      await expect(dialog).toContainText("sha256:");
      partnerPage.off("request", counter);
      assert.equal(extraRequests, 0, "Opening Receipt modal must not issue network requests");
      await dialog.getByRole("button", { name: /Close|إغلاق/ }).click();

      // Examiner L1 returns with returnNote.
      const l1Context = await setupBrowser.newContext({ ignoreHTTPSErrors: true, locale: "en-US" });
      const l1Page = await l1Context.newPage();
      await signIn(l1Page, env.runtimeOrigin, "/tasks", env.examinerL1);
      await openTask(l1Page, env.runtimeOrigin, TASKS.l1);
      await l1Page.locator(".formio-component-returnNote textarea").fill(RETURN_NOTE);
      await completeTask(l1Page, "Return");
      await l1Context.close();

      // Partner sees returnNote and resubmits for Submission 2.
      const returnedRow = await waitForDisclosureStatus(partnerPage, env.runtimeOrigin, TITLE, "Returned");
      await returnedRow.getByRole("button", { name: /Receipt #1|الإيصال #1/ }).click();
      await expect(partnerPage.getByRole("dialog")).toContainText(RETURN_NOTE);
      await partnerPage.getByRole("dialog").getByRole("button", { name: /Close|إغلاق/ }).click();

      await openTask(partnerPage, env.runtimeOrigin, TASKS.submit);
      await completeTask(partnerPage, "Submit");

      const resubmittedRow = await waitForDisclosureStatus(partnerPage, env.runtimeOrigin, TITLE, "Submitted");
      await resubmittedRow.getByRole("button", { name: /Receipt #2|الإيصال #2/ }).click();
      await expect(partnerPage.getByRole("dialog")).toContainText("#2");
    }, {
      ignoreHTTPSErrors: true,
      bypass: [keycloakHost, "*.dev.localhost", "*.egx.test"],
      args: ["--host-resolver-rules=MAP *.egx.test 127.0.0.1, MAP *.dev.localhost 127.0.0.1"],
    });
    } catch (error) {
      console.error("[partner-disclosure] offline=", JSON.stringify(offline));
      throw error;
    }

    assert.deepEqual(offline.externalRequests, [], `External requests detected: ${JSON.stringify(offline.externalRequests)}`);
    assert.deepEqual(offline.pageErrors, [], `Page errors detected: ${JSON.stringify(offline.pageErrors)}`);
  } finally {
    await setupBrowser.close();
  }
});
