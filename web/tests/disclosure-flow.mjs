// #75: the internal Disclosure Application, built and run end to end in the browser.
// Creator (Amira) builds the Definitions in the platform Studio and Elsa Studio; the Admin
// (Sara) publishes and grants roles; then Preparer -> Company Approver -> Examiner L1 ->
// Examiner L2 runs in Arabic in the Runtime, with Return, Accept, Reject, examinerNotes
// visibility, the Distinct-Actor refusal and a mid-flow Publish. The stack JSON arrives on
// stdin, or in EGX_DISCLOSURE_STACK when the test runner owns stdin.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { after, before, test } from "node:test";
import { chromium, expect } from "playwright/test";

const config = JSON.parse(process.env.EGX_DISCLOSURE_STACK || readFileSync(0, "utf8"));
const platformOrigin = new URL(config.studioUrl).origin;
const runtimeOrigin = new URL(config.runtimeUrl).origin;
const runtimeHome = `${runtimeOrigin}/runtime.html`;
const seeded = {
  creator: { username: "amira.hassan", password: "amira-dev-only" },
  reviewer: { username: "sara.adel", password: "sara-dev-only" },
};
const users = { ...seeded, ...config.users };

const APP = "disclosure";
const ENTITY = "Disclosure";
const ROLES = {
  preparer: "Preparer",
  approver: "CompanyApprover",
  l1: "ExaminerL1",
  l2: "ExaminerL2",
};
const TASKS = {
  approve: "موافقة الشركة",
  l1: "مراجعة المستوى الأول",
  l2: "مراجعة المستوى الثاني",
  submit: "تقديم",
};
const SECRET_NOTE = "ملاحظة الممتحن السرية 42";
const SECRET_NOTE_2 = "ملاحظة الممتحن الثانية 43";
const INITIAL_TITLE = "إفصاح الربع السنوي";
const REVISED_REASON = "سبب مصحح بعد الإرجاع";
const NEW_APPROVE_LABEL = "العنوان (الإصدار الثاني)";

let browser;
let adminPage;
let creatorPage;
let approverPage;
let l1Page;
let l2Page;
let preparerPage;
let elsaDefinitionsUrl;
let workflowDefinitionId;
let flowRecordId;
let rejectRecordId;

const circuits = new WeakMap();

async function newPage(locale) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, locale });
  const page = await context.newPage();
  page.setDefaultTimeout(20_000);
  page.on("pageerror", (error) => console.error(`[pageerror] ${error.message}`));
  page.on("websocket", (socket) => {
    if (!socket.url().includes("/_blazor")) return;
    const circuit = { connected: false };
    circuits.set(page, circuit);
    socket.on("framereceived", () => { circuit.connected = true; });
    socket.on("close", () => { if (circuits.get(page) === circuit) circuits.delete(page); });
  });
  return page;
}

async function signIn(page, origin, returnPath, user) {
  const target = `${origin}/bff/login?returnUrl=${encodeURIComponent(returnPath)}`;
  await page.goto(target);
  if (page.url().startsWith(`${origin}/`)) return;
  await page.locator("#username").fill(user.username);
  await page.locator("#password").fill(user.password);
  await page.locator("#kc-login").click();
  await page.waitForURL((url) => url.origin === origin, { timeout: 30_000 });
}

function escapeRegExp(value) {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

async function dumpDiagnostics(page, stage) {
  console.error(`[disclosure-flow] ${stage} failed at ${page.url()}`);
  try {
    console.error(`[disclosure-flow] title=${JSON.stringify(await page.title())}`);
    const bodyText = await page.locator("body").innerText();
    console.error(`[disclosure-flow] body=${JSON.stringify(bodyText.slice(0, 1500))}`);
    const dialogs = page.locator('[role="dialog"]');
    console.error(`[disclosure-flow] dialogs=${await dialogs.count()}`);
    for (let index = 0; index < Math.min(await dialogs.count(), 2); index++) {
      const html = await dialogs.nth(index).evaluate((element) => element.outerHTML);
      console.error(`[disclosure-flow] dialog ${index}=${html.slice(0, 3000)}`);
    }
    const inputs = await page.locator("input:visible").evaluateAll((elements) =>
      elements.map((element) => ({
        type: element.type,
        label: element.labels?.[0]?.innerText ?? null,
        ariaLabel: element.getAttribute("aria-label"),
        placeholder: element.getAttribute("placeholder"),
      })));
    console.error(`[disclosure-flow] inputs=${JSON.stringify(inputs)}`);
  } catch (error) {
    console.error(`[disclosure-flow] diagnostics failed: ${error.message}`);
  }
  try {
    const screenshot = `web/tests/disclosure-${stage}-failure.png`;
    await page.screenshot({ path: screenshot, fullPage: true });
    console.error(`[disclosure-flow] screenshot=${screenshot}`);
  } catch (error) {
    console.error(`[disclosure-flow] screenshot failed: ${error.message}`);
  }
  for (const name of ["StudioHost.log", "Api.log"]) {
    try {
      const log = readFileSync(`out/try-it/${name}`, "utf8");
      const relevant = log.split(/\r?\n/).filter((line) =>
        /elsa\/api|workflow-definition|WorkflowDefinitions|POST |400|500|fail:|warn:|Exception|error/i.test(line));
      console.error(`[disclosure-flow] ${name} relevant:\n${relevant.slice(-120).join("\n")}`);
    } catch (error) {
      console.error(`[disclosure-flow] ${name} unavailable: ${error.message}`);
    }
  }
}

async function saveDraft(page) {
  const [response] = await Promise.all([
    page.waitForResponse((res) => res.url().includes(`/api/design/applications/${APP}/definitions/`)
      && res.request().method() === "PUT"),
    page.getByRole("button", { name: "Save Draft", exact: true }).click(),
  ]);
  assert.ok(response.ok(), `Save Draft failed: ${response.status()}`);
  await expect(page.getByText("Draft saved.", { exact: true })).toBeVisible();
}

async function waitForMemberships(page) {
  await page.getByRole("heading", { name: "Memberships" }).waitFor();
}

async function pickDirectoryUser(page, user) {
  const search = page.getByLabel("Search users and groups");
  await search.fill(user.username);
  const result = page.getByRole("button", { name: new RegExp(`\\(${escapeRegExp(user.username)}\\)`) });
  await result.first().click();
  await expect(page.getByText(/^Selected: /)).toBeVisible();
}

async function grantMembership(page, user, options = {}) {
  await pickDirectoryUser(page, user);
  if (options.creator) await page.getByLabel("Creator", { exact: true }).check();
  if (options.reviewer) await page.getByLabel("Reviewer", { exact: true }).check();
  const [response] = await Promise.all([
    page.waitForResponse((res) => res.url().includes("/memberships/")
      && res.request().method() === "PUT" && res.ok()),
    page.getByRole("button", { name: "Grant", exact: true }).click(),
  ]);
  assert.ok(response.ok());
  await expect(page.getByRole("cell", { name: new RegExp(escapeRegExp(user.username)) }).first()).toBeVisible();
}

async function grantRole(page, user, role) {
  await pickDirectoryUser(page, user);
  const row = page.locator("li").filter({ has: page.getByText(role, { exact: true }) });
  const [response] = await Promise.all([
    page.waitForResponse((res) => res.url().includes(`/roles/${encodeURIComponent(role)}/grants/`)
      && res.request().method() === "PUT" && res.ok()),
    row.getByRole("button", { name: "Grant role" }).click(),
  ]);
  assert.ok(response.ok());
}

async function createApplicationAndMemberships() {
  adminPage = await newPage("en-US");
  await signIn(adminPage, platformOrigin, "/admin", users.reviewer);
  await adminPage.getByLabel("Slug", { exact: true }).fill(APP);
  await adminPage.getByLabel("Name", { exact: true }).fill("Disclosure");
  const [created] = await Promise.all([
    adminPage.waitForResponse((res) => res.url().endsWith("/api/admin/applications")
      && res.request().method() === "POST"),
    adminPage.getByRole("button", { name: "Create", exact: true }).click(),
  ]);
  assert.equal(created.status(), 201, "Application was not created");
  const row = adminPage.getByRole("row", { name: new RegExp(escapeRegExp(APP)) });
  await expect(row).toBeVisible();
  await row.getByRole("button", { name: "Manage" }).click();
  await adminPage.getByRole("heading", { name: APP, exact: true }).waitFor();
  await waitForMemberships(adminPage);

  for (const user of [users.preparer, users.companyApprover, users.examinerL1, users.examinerL2]) {
    await grantMembership(adminPage, user);
  }
  await grantMembership(adminPage, users.creator, { creator: true });
}

async function buildDataModel() {
  await creatorPage.goto(`${platformOrigin}/studio/${APP}/DataModel/${ENTITY}`);
  await creatorPage.getByRole("button", { name: "Add field", exact: true }).waitFor();
  await creatorPage.getByLabel("Entity").waitFor();
  const fields = [
    { name: "title", type: "string" },
    { name: "amount", type: "decimal", precision: "18", scale: "2" },
    { name: "reason", type: "string" },
    { name: "eventDate", type: "date" },
    { name: "examinerNotes", type: "string" },
    { name: "urgent", type: "boolean" },
  ];
  for (let i = 0; i < fields.length; i++) {
    await creatorPage.getByRole("button", { name: "Add field", exact: true }).click();
    const field = fields[i];
    await creatorPage.locator(`#field-${i}-name`).fill(field.name);
    await creatorPage.locator(`#field-${i}-type`).selectOption(field.type);
    if (field.precision) await creatorPage.locator(`#field-${i}-precision`).fill(field.precision);
    if (field.scale) await creatorPage.locator(`#field-${i}-scale`).fill(field.scale);
  }
  await saveDraft(creatorPage);
}

async function addFormComponent(page, { type, label, key }) {
  const palette = page.locator(`.egx-builder .formcomponents .formcomponent[data-key="${type}"]`);
  const form = page.locator(".egx-builder .formio-builder-form");
  const box = await form.boundingBox();
  await palette.dragTo(form, { targetPosition: { x: 30, y: Math.max(20, (box?.height ?? 100) - 10) } });
  const dialog = page.locator(".formio-dialog");
  await dialog.waitFor();
  await dialog.locator('input[name="data[label]"]').fill(label);
  await page.waitForTimeout(350);
  await dialog.locator('a.nav-link[href="#api"]').click();
  const keyInput = dialog.locator('input[name="data[key]"]');
  await keyInput.fill(key);
  await page.waitForTimeout(150);
  await keyInput.evaluate((element) => {
    element.dispatchEvent(new Event("change", { bubbles: true }));
    element.blur();
  });
  await page.waitForTimeout(150);
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await dialog.waitFor({ state: "detached" });
}

async function editComponentLabel(page, key, label) {
  const wrapper = page.locator(".egx-builder .builder-component")
    .filter({ has: page.locator(`.formio-component-${key}`) }).first();
  await wrapper.waitFor();
  await wrapper.hover();
  await wrapper.locator('[ref="editComponent"]').click();
  const dialog = page.locator(".formio-dialog");
  await dialog.waitFor();
  await dialog.locator('input[name="data[label]"]').fill(label);
  await page.waitForTimeout(350);
  await dialog.getByRole("button", { name: "Save", exact: true }).click();
  await dialog.waitFor({ state: "detached" });
}

async function buildForm(key, components, { rule = false } = {}) {
  await creatorPage.goto(`${platformOrigin}/studio/${APP}/form/${encodeURIComponent(key)}`);
  await creatorPage.locator(".egx-builder .formio-builder-form").waitFor();
  await creatorPage.getByLabel("Entity").fill(ENTITY);
  for (const component of components) await addFormComponent(creatorPage, component);
  if (rule) {
    await creatorPage.getByRole("button", { name: "Add Rule", exact: true }).click();
    const region = creatorPage.getByRole("region", { name: /^Rule / }).last();
    await region.waitFor();
    await region.getByLabel(/^Kind/).selectOption("required");
    await region.getByLabel(/^Field/).selectOption("reason");
    await region.getByLabel("Condition field").selectOption("urgent");
    await region.getByLabel("Condition operator").selectOption("eq");
    await region.getByLabel("Condition value", { exact: true }).selectOption("true");
    await region.getByRole("checkbox", { name: "Test value urgent" }).check();
  }
  await saveDraft(creatorPage);
}

const BASE_COMPONENTS = [
  { type: "textfield", label: "العنوان", key: "title" },
  { type: "number", label: "المبلغ", key: "amount" },
  { type: "textarea", label: "السبب", key: "reason" },
  { type: "day", label: "تاريخ الحدث", key: "eventDate" },
  { type: "checkbox", label: "عاجل", key: "urgent" },
];
const REVIEW_COMPONENTS = [...BASE_COMPONENTS, { type: "textarea", label: "ملاحظات الممتحن", key: "examinerNotes" }];

async function buildForms() {
  await buildForm("disclosure.submit", BASE_COMPONENTS, { rule: true });
  await buildForm("disclosure.approve", BASE_COMPONENTS);
  await buildForm("disclosure.reviewL1", REVIEW_COMPONENTS);
  await buildForm("disclosure.reviewL2", REVIEW_COMPONENTS);
}

function literal(typeName, value) {
  return { typeName, expression: { type: "Literal", value } };
}

const WORKFLOW_STEPS = [
  { id: "approve", name: TASKS.approve, form: "disclosure.approve", outcomes: ["Accept"], role: ROLES.approver },
  { id: "l1", name: TASKS.l1, form: "disclosure.reviewL1", outcomes: ["Accept", "Return"], role: ROLES.l1 },
  { id: "l2", name: TASKS.l2, form: "disclosure.reviewL2", outcomes: ["Accept", "Return", "Reject"], role: ROLES.l2, distinctFrom: "l1", escalation: ROLES.l1 },
  { id: "submit", name: TASKS.submit, form: "disclosure.submit", outcomes: ["Submit"], rule: "requester" },
];
const WORKFLOW_WIRING = {
  approve: { Accept: "l1" },
  l1: { Accept: "l2", Return: "submit" },
  l2: { Accept: "end", Return: "submit", Reject: "end" },
  submit: { Submit: "approve" },
};

function workflowActivityDocument(current) {
  const custom = { canStartWorkflow: false, runAsynchronously: false };
  const activities = [
    ...WORKFLOW_STEPS.map((step) => ({
      id: step.id, name: step.name, type: "EgxGenesis.Modules.Workflows.HumanTaskActivity",
      nodeId: null, version: 1, metadata: {},
      formKey: literal("String", step.form),
      outcome: { typeName: "String", memoryReference: {} },
      recordId: null,
      taskName: literal("String", step.name),
      assigneeId: null,
      completedAt: { typeName: "DateTimeOffset", memoryReference: {} },
      completedBy: { typeName: "Guid", memoryReference: {} },
      distinctFrom: step.distinctFrom ? literal("String", step.distinctFrom) : null,
      assignmentRole: step.role ? literal("String", step.role) : null,
      assignmentRule: step.rule ? literal("String", step.rule) : null,
      escalationRole: step.escalation ? literal("String", step.escalation) : null,
      allowedOutcomes: literal("String[]", JSON.stringify(step.outcomes)),
      customProperties: custom,
    })),
    { id: "end", name: "Done", type: "Elsa.Finish", nodeId: null, version: 1, metadata: {}, customProperties: custom },
    // Every step has an inbound arrow, so the flowchart must say where it starts (#526).
    { id: "start", name: "Start", type: "Elsa.Start", nodeId: null, version: 1, metadata: {}, customProperties: custom },
  ];
  const connections = Object.entries({ start: { Done: "approve" }, ...WORKFLOW_WIRING }).flatMap(([from, ports]) =>
    Object.entries(ports).map(([port, to]) => ({
      source: { port, activity: from }, target: { activity: to }, vertices: [],
    })));
  return {
    ...current,
    Name: "Disclosure",
    Description: null,
    Root: {
      ...current.Root,
      activities,
      connections,
      customProperties: { ...(current.Root.customProperties ?? {}), ...custom, notFoundConnections: [] },
    },
  };
}

function platformWorkflowDocument() {
  const activities = [
    ...WORKFLOW_STEPS.map((step) => ({
      id: step.id, name: step.name, type: "EgxGenesis.Modules.Workflows.HumanTaskActivity", version: 1,
      taskName: literal("String", step.name),
      formKey: literal("String", step.form),
      allowedOutcomes: literal("String[]", step.outcomes),
      ...(step.role ? { assignmentRole: literal("String", step.role) } : { assignmentRule: literal("String", step.rule) }),
      ...(step.distinctFrom ? { distinctFrom: literal("String", step.distinctFrom) } : {}),
      ...(step.escalation ? { escalationRole: literal("String", step.escalation) } : {}),
    })),
    { id: "end", name: "Done", type: "Elsa.Finish", version: 1 },
  ];
  const connections = Object.entries(WORKFLOW_WIRING).flatMap(([from, ports]) =>
    Object.entries(ports).map(([port, to]) => ({
      source: { activity: from, port }, target: { activity: to },
    })));
  return {
    type: "Elsa.Flowchart", version: 1, name: "Disclosure", variables: [],
    activities, connections,
  };
}

async function readDefinitionModel(page) {
  return page.evaluate(() => {
    const models = globalThis.monaco?.editor?.getModels?.() ?? [];
    return (models.find((model) => model.getValue().includes('"DefinitionId"')) ?? models.at(-1))?.getValue() ?? "";
  });
}

async function openWorkflowCode(page, editUrl) {
  await page.goto(editUrl);
  const codeTab = page.getByRole("tab", { name: /code view/i });
  await codeTab.waitFor();
  const deadline = Date.now() + 45_000;
  while (Date.now() < deadline) {
    const current = await readDefinitionModel(page);
    if (current.includes('"DefinitionId"')) return current;
    // Blazor Server can render the tab before the click handler is attached; retry until Monaco loads.
    await codeTab.click({ timeout: 5_000 }).catch(() => {});
    try {
      await page.waitForFunction(() => {
        const models = globalThis.monaco?.editor?.getModels?.() ?? [];
        return models.some((model) => model.getValue().includes('"DefinitionId"'));
      }, null, { timeout: 5_000 });
      return await readDefinitionModel(page);
    } catch {
      await page.waitForTimeout(500);
    }
  }
  throw new Error(`Elsa Studio Code View did not load at ${page.url()}`);
}

async function readWorkflowCode(page, editUrl) {
  return JSON.parse(await openWorkflowCode(page, editUrl));
}

async function writeWorkflowCode(page, editUrl) {
  const current = await openWorkflowCode(page, editUrl);
  const next = workflowActivityDocument(JSON.parse(current));
  const json = JSON.stringify(next, null, 2);
  await page.evaluate((value) => {
    const models = globalThis.monaco.editor.getModels();
    (models.find((model) => model.getValue().includes('"DefinitionId"')) ?? models.at(-1)).setValue(value);
  }, json);
  await page.waitForTimeout(800);
  await page.locator('button[label="Apply"]').click();
  await page.waitForTimeout(1_200);
}

async function waitForBlazorCircuit(page) {
  const deadline = Date.now() + 45_000;
  while (Date.now() < deadline) {
    if (circuits.get(page)?.connected) return;
    await page.waitForTimeout(200);
  }
  throw new Error(`Elsa Studio Blazor circuit did not connect at ${page.url()}`);
}

async function waitForDefinitionsList(page) {
  await waitForBlazorCircuit(page);
  const loading = page.getByText("Loading...", { exact: true }).first();
  const empty = page.getByText("No workflow definitions found", { exact: true }).first();
  const rows = page.locator(".definitions-table tbody tr");
  const progress = page.locator(".mud-progress-circular:visible, .mud-progress-linear:visible, [role='progressbar']:visible");
  const deadline = Date.now() + 45_000;
  while (Date.now() < deadline) {
    const listShown = (await empty.isVisible().catch(() => false))
      || (await rows.count().catch(() => 0)) > 0;
    const loadingVisible = await loading.isVisible().catch(() => false);
    const progressVisible = (await progress.count().catch(() => 0)) > 0;
    if (listShown && !loadingVisible && !progressVisible) return;
    await page.waitForTimeout(200);
  }
  throw new Error(`Elsa Studio workflow definitions list did not settle at ${page.url()}`);
}

async function submitCreateWorkflowDialog(page, dialog) {
  const editedPath = /\/workflows\/definitions\/[^/]+\/edit$/;
  for (let attempt = 1; attempt <= 3; attempt++) {
    const nameInput = dialog.locator('input[type="text"]:visible').first();
    await nameInput.waitFor();
    await nameInput.fill("Disclosure");
    await nameInput.press("Tab");
    await page.waitForTimeout(300);
    const deadline = Date.now() + 15_000;
    let clicked = false;
    while (Date.now() < deadline) {
      if (editedPath.test(new URL(page.url()).pathname)) return;
      const openDialog = page.getByRole("dialog")
        .filter({ has: page.locator('input[type="text"]') }).last();
      if (!(await openDialog.isVisible().catch(() => false))) {
        // A successful create closes the dialog and navigates in the same round trip.
        await page.waitForTimeout(1_500);
        if (editedPath.test(new URL(page.url()).pathname)) return;
        break;
      }
      const input = openDialog.locator('input[type="text"]:visible').first();
      if (await input.isVisible().catch(() => false) && (await input.inputValue()) !== "Disclosure") {
        await input.fill("Disclosure");
        await input.press("Tab");
      }
      if (!clicked) {
        const confirm = openDialog.getByRole("button", { name: /^(ok|create|confirm)$/i }).last();
        const fallback = openDialog.locator("button.mud-button-text-primary, button.mud-button-filled-primary").last();
        const button = (await confirm.count()) ? confirm : fallback;
        // Blazor can replace the button while Playwright waits for stability; force avoids that race.
        await button.click({ force: true, timeout: 5_000 }).catch(() => {});
        clicked = true;
      }
      await page.waitForTimeout(250);
    }
    if (editedPath.test(new URL(page.url()).pathname)) return;
    if (attempt < 3) {
      console.error(`[disclosure-flow] workflow create attempt ${attempt} did not reach the editor at ${page.url()}; reloading the definitions page`);
      await page.reload();
      dialog = await openCreateWorkflowDialog(page);
    }
  }
  throw new Error(`Elsa Studio did not open the new workflow editor after 3 attempts (url=${page.url()})`);
}

async function openCreateWorkflowDialog(page) {
  await waitForDefinitionsList(page);
  const trigger = page.getByRole("button", { name: /create workflow/i });
  await trigger.waitFor();
  const dialogForName = () => page.getByRole("dialog")
    .filter({ has: page.locator('input[type="text"]') }).last();
  const deadline = Date.now() + 45_000;
  while (Date.now() < deadline) {
    if (await dialogForName().isVisible().catch(() => false)) return dialogForName();
    // Blazor Server renders the button before the circuit is interactive; a click can be lost.
    await trigger.click({ timeout: 5_000 }).catch(() => {});
    try {
      await dialogForName().waitFor({ state: "visible", timeout: 4_000 });
      return dialogForName();
    } catch {
      await page.waitForTimeout(500);
    }
  }
  throw new Error(`Elsa Studio did not open the New workflow dialog at ${page.url()}`);
}

async function buildWorkflow() {
  try {
    await creatorPage.goto(`${platformOrigin}/studio/${APP}`);
    const workflowLink = creatorPage.getByRole("link", { name: "Workflow designer" });
    await workflowLink.waitFor();
    await expect.poll(() => workflowLink.getAttribute("href")).toMatch(/^https:\/\//);
    elsaDefinitionsUrl = (await workflowLink.getAttribute("href")).replace(/\/+$/, "");

    // Elsa Studio shares Keycloak's SSO session with the Creator's BFF login; log in if asked.
    await creatorPage.goto(elsaDefinitionsUrl);
    if (new URL(creatorPage.url()).origin !== new URL(elsaDefinitionsUrl).origin) {
      if (await creatorPage.locator("#username").count()) {
        await creatorPage.locator("#username").fill(users.creator.username);
        await creatorPage.locator("#password").fill(users.creator.password);
        await creatorPage.locator("#kc-login").click();
      }
      await creatorPage.waitForURL((url) => url.origin === new URL(elsaDefinitionsUrl).origin, { timeout: 30_000 });
    }
    const dialog = await openCreateWorkflowDialog(creatorPage);
    await submitCreateWorkflowDialog(creatorPage, dialog);
    workflowDefinitionId = new URL(creatorPage.url()).pathname.split("/").at(-2);
    const editUrl = creatorPage.url();
    await writeWorkflowCode(creatorPage, editUrl);

    // The platform-side Workflow Draft that Publish validates (#176).
    await creatorPage.goto(`${platformOrigin}/studio/${APP}/Workflow/${encodeURIComponent(workflowDefinitionId)}`);
    const textarea = creatorPage.locator(`textarea[aria-label="Workflow ${workflowDefinitionId} JSON"]`);
    await textarea.waitFor();
    await textarea.fill(JSON.stringify(platformWorkflowDocument(), null, 2));
    await saveDraft(creatorPage);
  } catch (error) {
    await dumpDiagnostics(creatorPage, "workflow");
    throw error;
  }
}

async function configureRole(role, { preset, examinerNotes }) {
  await creatorPage.goto(`${platformOrigin}/studio/${APP}/RolePermissions/${encodeURIComponent(role)}`);
  await creatorPage.getByRole("button", { name: "Fields (6)" }).waitFor();
  await creatorPage.getByRole("button", { name: preset, exact: true }).click();
  await creatorPage.getByRole("button", { name: "Fields (6)" }).click();
  if (examinerNotes === "hidden") {
    await creatorPage.getByRole("button", { name: `${ENTITY}.examinerNotes Hidden` }).click();
  } else if (examinerNotes === "write") {
    await creatorPage.getByRole("button", { name: `${ENTITY}.examinerNotes Write` }).click();
  }
  await saveDraft(creatorPage);
}

async function buildRoles() {
  await configureRole(ROLES.preparer, { preset: "Requester", examinerNotes: "hidden" });
  await configureRole(ROLES.approver, { preset: "Read only", examinerNotes: "hidden" });
  await configureRole(ROLES.l1, { preset: "Read only", examinerNotes: "write" });
  await configureRole(ROLES.l2, { preset: "Read only", examinerNotes: "write" });
}

async function chooseOption(page, selectorButton, option) {
  await selectorButton.click();
  await page.getByRole("option", { name: option, exact: true }).click();
}

async function buildEntryPoint() {
  await creatorPage.goto(`${platformOrigin}/studio/${APP}/EntryPoint/submit`);
  await creatorPage.getByRole("combobox", { name: "Form", exact: true }).waitFor();
  await expect.poll(async () => {
    await creatorPage.getByRole("combobox", { name: "Form", exact: true }).click();
    const count = await creatorPage.getByRole("option", { name: "disclosure.submit", exact: true }).count();
    if (count) return true;
    await creatorPage.keyboard.press("Escape");
    return false;
  }).toBe(true);
  await creatorPage.getByRole("option", { name: "disclosure.submit", exact: true }).click();
  await chooseOption(creatorPage, creatorPage.getByRole("combobox", { name: "Workflow", exact: true }), workflowDefinitionId);
  await chooseOption(creatorPage, creatorPage.getByRole("combobox", { name: "Entity", exact: true }), ENTITY);
  await saveDraft(creatorPage);
}

async function submitForReview(page) {
  await page.goto(`${platformOrigin}/review?application=${APP}`);
  const submit = page.getByRole("button", { name: "Submit for review", exact: true });
  await submit.waitFor();
  await submit.click();
  await expect(page.getByText("Draft submitted for review.", { exact: true })).toBeVisible();
}

async function publishRelease(page, releaseNo) {
  await page.goto(`${platformOrigin}/review?application=${APP}`);
  const publish = page.getByRole("button", { name: "Publish", exact: true });
  await publish.waitFor();
  await publish.click();
  await expect(page.getByText(new RegExp(`Release ${releaseNo} published\\.`))).toBeVisible({ timeout: 30_000 });
}

async function grantPublishedRoles() {
  await adminPage.goto(`${platformOrigin}/admin`);
  const row = adminPage.getByRole("row", { name: new RegExp(escapeRegExp(APP)) });
  await row.getByRole("button", { name: "Manage" }).click();
  await adminPage.getByRole("heading", { name: APP, exact: true }).waitFor();
  await adminPage.getByText(ROLES.preparer, { exact: true }).waitFor();
  await grantRole(adminPage, users.preparer, ROLES.preparer);
  await grantRole(adminPage, users.companyApprover, ROLES.approver);
  await grantRole(adminPage, users.examinerL1, ROLES.l1);
  await grantRole(adminPage, users.examinerL1, ROLES.l2);
  await grantRole(adminPage, users.examinerL2, ROLES.l2);
}

async function signInRuntime(user) {
  const page = await newPage("ar-EG");
  await signIn(page, runtimeOrigin, "/runtime.html", user);
  return page;
}

async function chooseEntryPoint(page) {
  await page.goto(runtimeHome);
  const entry = page.getByRole("button", { name: "submit", exact: true });
  await entry.waitFor();
  await entry.click();
  await expect(page.getByRole("button", { name: "ابدأ", exact: true })).toBeVisible();
}

async function fillDay(page, key, isoDate) {
  const [year, month, day] = isoDate.split("-");
  const component = page.locator(`.formio-component-${key}`).first();
  for (const [part, value] of [["day", day], ["month", month], ["year", year]]) {
    const target = component.locator(`[ref="${part}"]`).first();
    if (await target.count() === 0) throw new Error(`No ${part} input in day component ${key}`);
    const tag = await target.evaluate((element) => element.tagName);
    if (tag === "SELECT") {
      await target.selectOption(value);
    } else {
      await target.fill(String(Number(value)));
    }
  }
}

async function fillSubmitForm(page, data) {
  await page.locator(".formio-component-title").waitFor();
  await page.locator(".formio-component-title input").fill(data.title);
  await page.locator(".formio-component-amount input").fill("1250.50");
  await page.locator(".formio-component-reason textarea").fill(data.reason);
  await fillDay(page, "eventDate", "2026-12-18");
  if (data.urgent) await page.locator(".formio-component-urgent input[type=checkbox]").check();
}

async function startDisclosure(page, data) {
  await chooseEntryPoint(page);
  await page.locator(".formio-component-title").waitFor();
  await fillSubmitForm(page, data);
  const responsePromise = page.waitForResponse((res) => res.url().includes("/api/runtime/entry-points/")
    && res.request().method() === "POST");
  await page.getByRole("button", { name: "ابدأ", exact: true }).click();
  const response = await responsePromise;
  assert.ok(response.ok(), `Entry Point start failed: ${response.status()} ${await response.text()}`);
  const body = await response.json();
  await expect(page.getByText(new RegExp(`تم بدء سير العمل\\. \\(${body.recordId}\\)`))).toBeVisible();
  return body.recordId;
}

async function openTask(page, name) {
  const deadline = Date.now() + 40_000;
  while (Date.now() < deadline) {
    await Promise.all([
      page.waitForResponse((res) => new URL(res.url()).pathname === "/api/tasks"
        && res.request().method() === "GET"),
      page.goto(`${runtimeOrigin}/tasks`),
    ]);
    const row = page.getByRole("row", { name: new RegExp(escapeRegExp(name)) }).first();
    if (await row.count()) {
      const claim = row.getByRole("button", { name: "خذ المهمة" });
      if (await claim.count()) await claim.click();
      else {
        const open = row.locator("a").first();
        if (await open.count()) await open.click();
        else await row.click();
      }
      await page.locator("#task-title").waitFor({ timeout: 10_000 });
      if ((await page.locator("#task-title").innerText()).trim() === name) {
        return {
          taskId: new URL(page.url()).pathname.split("/").filter(Boolean).at(-1),
        };
      }
    }
    await page.waitForTimeout(500);
  }
  throw new Error(`Task "${name}" did not open in the inbox`);
}

async function completeTask(page, outcome) {
  const [response] = await Promise.all([
    page.waitForResponse((res) => /\/api\/tasks\/[^/]+\/complete$/.test(new URL(res.url()).pathname)
      && res.request().method() === "POST"),
    page.getByRole("button", { name: outcome, exact: true }).click(),
  ]);
  assert.ok(response.ok(), `Complete ${outcome} failed: ${response.status()} ${await response.text()}`);
}

async function recordHistoryOutcomes(page, recordId) {
  const historyResponse = page.waitForResponse((res) =>
    new URL(res.url()).pathname === `/api/records/${ENTITY}/${recordId}/history`);
  await page.goto(`${runtimeOrigin}/records/${ENTITY}/${recordId}`);
  await historyResponse;
  await page.getByRole("heading", { name: "السجل" }).waitFor();
  await expect(page.locator("table tbody tr").first()).toBeVisible();
  return page.locator("table tbody tr").allInnerTexts();
}

before(async () => {
  browser = await chromium.launch({
    args: ["--host-resolver-rules=MAP *.egx.test 127.0.0.1, MAP *.dev.localhost 127.0.0.1"],
  });
  await createApplicationAndMemberships();

  creatorPage = await newPage("en-US");
  await signIn(creatorPage, platformOrigin, "/studio/", users.creator);
  await buildDataModel();
  await buildForms();
  await buildWorkflow();
  await buildRoles();
  await buildEntryPoint();
  await submitForReview(creatorPage);
  await publishRelease(adminPage, 1);
  await grantPublishedRoles();

  preparerPage = await signInRuntime(users.preparer);
  approverPage = await signInRuntime(users.companyApprover);
  l1Page = await signInRuntime(users.examinerL1);
  l2Page = await signInRuntime(users.examinerL2);
});

after(async () => {
  await browser?.close();
});

test("Disclosure_application_is_created", async () => {
  await preparerPage.goto(runtimeHome);
  // No Theme is published, so the Runtime shows the Application's own name (#530).
  await expect(preparerPage.getByRole("heading", { name: "Disclosure", exact: true })).toBeVisible();
  await expect(preparerPage.getByRole("button", { name: "submit", exact: true })).toBeVisible();
});

test("Urgent_disclosure_requires_reason", async () => {
  await chooseEntryPoint(preparerPage);
  await fillSubmitForm(preparerPage, { title: "إفصاح عاجل", reason: "", urgent: true });
  await preparerPage.getByRole("button", { name: "ابدأ", exact: true }).click();
  await expect(preparerPage.getByText("لم يبدأ سير العمل؛ صحّح هذه الحقول:", { exact: true })).toBeVisible();
  await expect(preparerPage.getByText(/السبب: /)).toBeVisible();
  await expect(preparerPage.getByText(/تم بدء سير العمل\./)).toHaveCount(0);
  const records = await preparerPage.evaluate(async () => {
    const response = await fetch("/api/records/Disclosure");
    return response.json();
  });
  assert.deepEqual(records, []);
});

test("Workflow_offers_submit_approve_l1_l2", async () => {
  const editUrl = `${elsaDefinitionsUrl}/${workflowDefinitionId}/edit`;
  const doc = await readWorkflowCode(creatorPage, editUrl);
  const root = doc.Root ?? doc.root;
  const activities = root.activities;
  const outcomes = (step) => {
    const value = step.allowedOutcomes?.expression?.value;
    return Array.isArray(value) ? value : JSON.parse(value);
  };
  const byId = Object.fromEntries(activities.map((activity) => [activity.id, activity]));
  for (const step of WORKFLOW_STEPS) {
    assert.ok(byId[step.id], `missing activity ${step.id}`);
    assert.equal(byId[step.id].type, "EgxGenesis.Modules.Workflows.HumanTaskActivity");
    assert.deepEqual(outcomes(byId[step.id]), step.outcomes);
    assert.equal(byId[step.id].formKey?.expression?.value, step.form);
  }
  assert.equal(byId.l2.distinctFrom?.expression?.value, "l1");
  assert.equal(byId.submit.assignmentRule?.expression?.value, "requester");
  assert.equal(activities[0].id, "approve");
  const connection = (from, port) => root.connections.find((edge) =>
    edge.source.activity === from && edge.source.port === port)?.target.activity;
  assert.equal(connection("l1", "Return"), "submit");
  assert.equal(connection("l2", "Return"), "submit");
  assert.equal(connection("submit", "Submit"), "approve");
  assert.equal(connection("l2", "Reject"), "end");
});

test("Entry_point_starts_disclosure", async () => {
  flowRecordId = await startDisclosure(preparerPage, {
    title: INITIAL_TITLE,
    reason: "سبب الإفصاح الأول",
    urgent: true,
  });
  assert.match(flowRecordId, /^[0-9a-f-]{36}$/);
});

test("Disclosure_flow_returns_accepts_and_rejects", { timeout: 180_000 }, async () => {
  await openTask(approverPage, TASKS.approve);
  await expect(approverPage.locator(".formio-component-title input")).toBeVisible();
  await expect(approverPage.locator(".formio-component-title input")).toBeDisabled();
  await expect(approverPage.locator(".formio-component-examinerNotes")).toHaveCount(0);
  await completeTask(approverPage, "Accept");

  await openTask(l1Page, TASKS.l1);
  await l1Page.locator(".formio-component-examinerNotes textarea").fill(SECRET_NOTE);
  await completeTask(l1Page, "Return");

  const resubmit = await openTask(preparerPage, TASKS.submit);
  assert.ok(resubmit.taskId);
  await expect(preparerPage.locator(".formio-component-examinerNotes")).toHaveCount(0);
  await preparerPage.locator(".formio-component-reason textarea").fill(REVISED_REASON);
  await completeTask(preparerPage, "Submit");

  await openTask(approverPage, TASKS.approve);
  await completeTask(approverPage, "Accept");

  await openTask(l1Page, TASKS.l1);
  await expect(l1Page.locator(".formio-component-examinerNotes textarea")).toHaveValue(SECRET_NOTE);
  await completeTask(l1Page, "Accept");

  await openTask(l2Page, TASKS.l2);
  await expect(l2Page.locator(".formio-component-examinerNotes textarea")).toHaveValue(SECRET_NOTE);
  await l2Page.locator(".formio-component-examinerNotes textarea").fill(SECRET_NOTE_2);
  await completeTask(l2Page, "Accept");

  const history = await recordHistoryOutcomes(preparerPage, flowRecordId);
  assert.ok(history.some((row) => row.includes(TASKS.l1) && row.includes("Return")), "history lacks Return");
  assert.ok(history.some((row) => row.includes(TASKS.submit) && row.includes("Submit")), "history lacks Submit");
  assert.ok(history.some((row) => row.includes(TASKS.l2) && row.includes("Accept")), "history lacks final Accept");

  rejectRecordId = await startDisclosure(preparerPage, {
    title: "إفصاح للرفض",
    reason: "سبب الرفض",
    urgent: false,
  });
  await openTask(approverPage, TASKS.approve);
  await completeTask(approverPage, "Accept");
  await openTask(l1Page, TASKS.l1);
  await completeTask(l1Page, "Accept");
  await openTask(l2Page, TASKS.l2);
  await completeTask(l2Page, "Reject");
  const rejected = await recordHistoryOutcomes(preparerPage, rejectRecordId);
  assert.ok(rejected.some((row) => row.includes(TASKS.l2) && row.includes("Reject")), "history lacks Reject");
});

test("Role_examinerNotes_is_hidden_from_preparer", async () => {
  assert.ok(flowRecordId, "run Disclosure_flow_returns_accepts_and_rejects first");
  const recordResponse = preparerPage.waitForResponse((res) =>
    new URL(res.url()).pathname === `/api/records/${ENTITY}/${flowRecordId}`);
  await preparerPage.goto(`${runtimeOrigin}/records/${ENTITY}/${flowRecordId}`);
  await recordResponse;
  await preparerPage.getByRole("heading", { name: "السجل" }).waitFor();
  await expect(preparerPage.getByText("title", { exact: true })).toBeVisible();
  const pageText = await preparerPage.locator("main").innerText();
  assert.equal(pageText.includes("examinerNotes"), false, "preparer sees the examinerNotes field");
  assert.equal(pageText.includes(SECRET_NOTE_2), false, "preparer sees the examinerNotes value");
  const record = await preparerPage.evaluate(async (id) => {
    const response = await fetch(`/api/records/Disclosure/${id}`);
    return response.json();
  }, flowRecordId);
  assert.equal("examinerNotes" in (record.data ?? record.record?.data ?? {}), false);
  assert.equal(JSON.stringify(record).includes(SECRET_NOTE_2), false);
});

test("L1_and_L2_must_be_different_people", { timeout: 120_000 }, async () => {
  const recordId = await startDisclosure(preparerPage, {
    title: "إفصاح لقاعدة الفاعل المختلف",
    reason: "سبب اختبار الفاعل المختلف",
    urgent: false,
  });
  await openTask(approverPage, TASKS.approve);
  await completeTask(approverPage, "Accept");
  await openTask(l1Page, TASKS.l1);
  await completeTask(l1Page, "Accept");

  const l2Task = await l2Page.evaluate(async () => {
    const deadline = Date.now() + 30_000;
    while (Date.now() < deadline) {
      const response = await fetch("/api/tasks");
      const tasks = await response.json();
      const task = tasks.find((candidate) => candidate.name === "مراجعة المستوى الثاني");
      if (task) return task;
      await new Promise((resolve) => setTimeout(resolve, 400));
    }
    return null;
  });
  assert.ok(l2Task?.id, "L2 task did not appear for the L2 role holder");

  await l1Page.goto(`${runtimeOrigin}/tasks`);
  await expect(l1Page.getByRole("row", { name: new RegExp(escapeRegExp(TASKS.l2)) })).toHaveCount(0);
  await l1Page.goto(`${runtimeOrigin}/tasks/${l2Task.id}?applicationId=${l2Task.applicationId}`);
  await expect(l1Page.getByText("لم يتم العثور على المهمة.", { exact: true }).first()).toBeVisible();
  const refusal = await l1Page.evaluate(async (task) => {
    const csrf = (await (await fetch("/bff/csrf", { credentials: "same-origin" })).json()).token;
    const response = await fetch(`/api/tasks/${task.id}/claim`, {
      method: "POST",
      credentials: "same-origin",
      headers: { "Content-Type": "application/json", "X-CSRF-Token": csrf },
      body: JSON.stringify({ applicationId: task.applicationId, revision: task.revision }),
    });
    return { status: response.status, body: await response.json() };
  }, l2Task);
  assert.equal(refusal.status, 403);
  assert.equal(refusal.body.error, "distinct_actor");

  await openTask(l2Page, TASKS.l2);
  await completeTask(l2Page, "Reject");
  const history = await recordHistoryOutcomes(preparerPage, recordId);
  assert.ok(history.some((row) => row.includes(TASKS.l2) && row.includes("Reject")));
});

test("Mid_flow_publish_keeps_instance_form", { timeout: 180_000 }, async () => {
  const recordId = await startDisclosure(preparerPage, {
    title: "إفصاح لاختبار الإصدار",
    reason: "سبب اختبار الإصدار",
    urgent: false,
  });

  // Creator edits the Approve Form in the Studio, then the Reviewer publishes Release 2.
  await creatorPage.goto(`${platformOrigin}/studio/${APP}/form/disclosure.approve`);
  await creatorPage.locator(".egx-builder .formio-builder-form .formio-component-title").waitFor();
  await editComponentLabel(creatorPage, "title", NEW_APPROVE_LABEL);
  await saveDraft(creatorPage);
  await submitForReview(creatorPage);
  await publishRelease(adminPage, 2);

  await openTask(approverPage, TASKS.approve);
  await expect(approverPage.getByText("v1", { exact: true })).toBeVisible();
  const taskText = await approverPage.locator("main").innerText();
  assert.equal(taskText.includes("العنوان"), true, "the pinned Form label is missing");
  assert.equal(taskText.includes(NEW_APPROVE_LABEL), false, "the task used the new Release's Form");
  assert.ok(recordId);
});
