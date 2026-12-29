// Issue #97: the API and integration demo. One automated proof against the built dev stack:
// setup through product routes, Partner users with real TOTP MFA and Personal API Tokens,
// the three-step Disclosure through Runtime Step Endpoints, a parameterised PostgreSQL Data
// Operation feeding a Workflow, a real uncertain non-idempotent failure with an Incident and
// Resolve, the Application's docs/OpenAPI, and scripts/demo-api.sh. No direct database access.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHmac, randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import net from "node:net";
import { after, test } from "node:test";
import { fileURLToPath } from "node:url";
import { crc32 } from "node:zlib";
import { request } from "playwright/test";

const rawStack = process.env.EGX_DISCLOSURE_STACK
  || (!process.env.EGX_BASE_URL ? readFileSync(0, "utf8") : "");
const config = rawStack.trim() ? JSON.parse(rawStack) : {};
const platformOrigin = (config.studioUrl
  ? new URL(config.studioUrl).origin
  : (process.env.EGX_BASE_URL ?? "https://dev.localhost:5235")).replace(/\/+$/, "");
const platformUrl = new URL(platformOrigin);
const keycloakUrl = (config.keycloakUrl ?? process.env.KEYCLOAK_URL ?? "http://127.0.0.1:8080").replace(/\/+$/, "");
const realm = config.realm ?? process.env.KEYCLOAK_REALM ?? "egx-genesis";
const adminUsername = "sara.adel";
const adminPassword = "sara-dev-only";
const postgresSecret = "egx-app-dev-only";
const faultySecret = "faulty-source-secret";
const ENTITY = "Disclosure";
const ROLES = { preparer: "Preparer", approver: "Approver", examiner: "Examiner", operator: "Operator", workflow: "Workflow" };

const secretValues = new Set([postgresSecret, faultySecret]);
const captured = [];
const originalStdoutWrite = process.stdout.write.bind(process.stdout);
const originalStderrWrite = process.stderr.write.bind(process.stderr);
process.stdout.write = function writeStdout(chunk, ...rest) {
  captured.push(typeof chunk === "string" ? chunk : Buffer.from(chunk).toString("utf8"));
  return originalStdoutWrite(chunk, ...rest);
};
process.stderr.write = function writeStderr(chunk, ...rest) {
  captured.push(typeof chunk === "string" ? chunk : Buffer.from(chunk).toString("utf8"));
  return originalStderrWrite(chunk, ...rest);
};

function redact(value) {
  let text = String(value);
  for (const secret of secretValues) {
    if (secret) text = text.split(secret).join("<redacted>");
  }
  return text;
}

const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function poll(deadlineMs, run, what) {
  const end = Date.now() + deadlineMs;
  let last;
  while (Date.now() < end) {
    const outcome = await run();
    if (outcome?.done) return outcome.value;
    last = outcome?.last;
    await delay(250);
  }
  throw new Error(`Timed out after ${deadlineMs} ms waiting for ${what}${last === undefined ? "" : `: ${redact(last)}`}`);
}

function base32Decode(value) {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = 0;
  let buffer = 0;
  const out = [];
  for (const ch of String(value).replace(/=+$/, "").toUpperCase()) {
    if (/\s/.test(ch)) continue;
    const index = alphabet.indexOf(ch);
    if (index < 0) throw new Error(`Invalid base32 character in TOTP secret`);
    buffer = (buffer << 5) | index;
    bits += 5;
    if (bits >= 8) {
      bits -= 8;
      out.push((buffer >> bits) & 0xff);
    }
  }
  return Buffer.from(out);
}

function totpCode(key, counter) {
  const msg = Buffer.alloc(8);
  msg.writeBigUInt64BE(counter);
  const digest = createHmac("sha1", key).update(msg).digest();
  const offset = digest[digest.length - 1] & 0x0f;
  const binary = ((digest[offset] & 0x7f) << 24) | (digest[offset + 1] << 16)
    | (digest[offset + 2] << 8) | digest[offset + 3];
  return String(binary % 1_000_000).padStart(6, "0");
}

const counterNow = () => BigInt(Math.floor(Date.now() / 30_000));

function decodeHtml(value) {
  return value.replaceAll("&amp;", "&").replaceAll("&#x27;", "'").replaceAll("&quot;", "\"")
    .replaceAll("&lt;", "<").replaceAll("&gt;", ">");
}

function parseForm(html) {
  const match = /<form[^>]*action="([^"]*)"[^>]*>([\s\S]*?)<\/form>/i.exec(html);
  if (!match) return null;
  const fields = {};
  for (const input of match[2].matchAll(/<input[^>]*>/gi)) {
    const tag = input[0];
    const name = /name="([^"]*)"/i.exec(tag)?.[1];
    const value = /value="([^"]*)"/i.exec(tag)?.[1];
    const type = /type="([^"]*)"/i.exec(tag)?.[1]?.toLowerCase();
    if (!name || value === undefined || type === "submit" || type === "button"
      || type === "checkbox" || type === "radio") continue;
    fields[decodeHtml(name)] = decodeHtml(value);
  }
  return { action: decodeHtml(match[1]), fields };
}

// Drives the real OIDC authorization-code flow (no browser): challenge, HTML login form,
// callback redemption, host-only session cookie. Handles TOTP enrolment and the OTP step.
async function signIn(base, username, password, options = {}) {
  const context = await request.newContext({ ignoreHTTPSErrors: true });
  let response = await context.get(`${base}/bff/login`, { maxRedirects: 20 });
  let totpKey = options.totpKey ?? null;
  let usedCounter = options.usedCounter ?? null;
  let enrolledHere = false;
  let submittedTotp = false;
  let submittedOtp = false;
  for (let hop = 0; hop < 30; hop += 1) {
    const html = await response.text();
    const currentUrl = response.url();
    if (currentUrl.startsWith(base) && !currentUrl.includes("/signin-oidc")) {
      const user = await context.get(`${base}/bff/user`);
      if (user.status() !== 200) {
        await context.dispose();
        throw new Error(`Signed in but /bff/user returned ${user.status()}`);
      }
      return { context, totpKey, usedCounter, enrolledHere, otpSubmitted: submittedOtp };
    }
    const form = parseForm(html);
    if (!form) {
      await context.dispose();
      throw new Error(`Keycloak login served no form at ${currentUrl} (${response.status()})`);
    }
    const fields = { ...form.fields };
    if (html.includes('name="username"')) {
      fields.username = username;
      fields.password = password;
    }
    if (html.includes('name="totp"')) {
      if (submittedTotp) {
        await context.dispose();
        throw new Error("Keycloak rejected the TOTP enrolment code");
      }
      if (fields.totpSecret) {
        totpKey = Buffer.from(fields.totpSecret.replace(/\s+/g, ""), "utf8");
        usedCounter = counterNow();
        enrolledHere = true;
        secretValues.add(totpKey.toString("utf8"));
      }
      if (!totpKey) {
        await context.dispose();
        throw new Error("Keycloak TOTP enrolment served no secret");
      }
      if (usedCounter === null) usedCounter = counterNow();
      fields.totp = totpCode(totpKey, usedCounter);
      if (!fields.userLabel && html.includes('name="userLabel"')) fields.userLabel = "egx-api-demo";
      submittedTotp = true;
    }
    if (html.includes('name="otp"')) {
      if (submittedOtp) {
        await context.dispose();
        throw new Error("Keycloak rejected the TOTP code");
      }
      if (!totpKey) {
        await context.dispose();
        throw new Error("Keycloak asked for an OTP code without a TOTP secret");
      }
      // Keycloak refuses a replayed TOTP counter, so wait for the clock window to advance
      // instead of guessing a look-ahead code.
      const deadline = Date.now() + 35_000;
      let now = counterNow();
      while (usedCounter !== null && now <= usedCounter) {
        if (Date.now() > deadline) {
          await context.dispose();
          throw new Error("Timed out waiting for a fresh TOTP window");
        }
        await delay(250);
        now = counterNow();
      }
      usedCounter = now;
      fields.otp = totpCode(totpKey, usedCounter);
      submittedOtp = true;
    }
    response = await context.post(form.action, { form: fields, maxRedirects: 0 });
    const status = response.status();
    if (status >= 300 && status < 400) {
      const location = new URL(response.headers().location, response.url()).toString();
      if (location.startsWith(base) && new URL(location).pathname === "/") {
        const user = await context.get(`${base}/bff/user`);
        if (user.status() !== 200) {
          await context.dispose();
          throw new Error(`Signed in but /bff/user returned ${user.status()}`);
        }
        return { context, totpKey, usedCounter, enrolledHere, otpSubmitted: submittedOtp };
      }
      response = await context.get(location, { maxRedirects: 20 });
    }
  }
  await context.dispose();
  throw new Error("Keycloak login did not complete");
}

async function csrf(context, origin) {
  const response = await context.get(`${origin}/bff/csrf`);
  assert.equal(response.status(), 200, `GET ${origin}/bff/csrf returned ${response.status()}`);
  return (await response.json()).token;
}

async function sendJson(context, method, url, body, token) {
  const headers = {};
  if (token) headers["x-csrf-token"] = token;
  return context.fetch(url, {
    method,
    headers,
    data: body === undefined ? undefined : body,
  });
}

async function keycloakAdminToken() {
  const response = await fetch(`${keycloakUrl}/realms/master/protocol/openid-connect/token`, {
    method: "POST",
    headers: { "content-type": "application/x-www-form-urlencoded" },
    body: new URLSearchParams({
      grant_type: "password",
      client_id: "admin-cli",
      username: "admin",
      password: process.env.KEYCLOAK_ADMIN_PASSWORD ?? "admin-dev-only",
    }),
  });
  assert.equal(response.status, 200, `Keycloak master token returned ${response.status}`);
  return (await response.json()).access_token;
}

async function keycloakRequest(token, path, options = {}) {
  const headers = { authorization: `Bearer ${token}` };
  if (options.body !== undefined) headers["content-type"] = "application/json";
  const response = await fetch(`${keycloakUrl}/admin/realms/${realm}${path}`, {
    method: options.method ?? "GET",
    headers,
    body: options.body,
  });
  if (!response.ok) {
    throw new Error(`${options.method ?? "GET"} ${path} returned ${response.status}: ${await response.text()}`);
  }
  const text = await response.text();
  return text ? JSON.parse(text) : null;
}

async function configurePartnerUser(token, userId, partnerId, password, first, last) {
  const existing = await keycloakRequest(token, `/users/${encodeURIComponent(userId)}`);
  await keycloakRequest(token, `/users/${encodeURIComponent(userId)}`, {
    method: "PUT",
    body: JSON.stringify({
      ...existing,
      firstName: existing.firstName || first,
      lastName: existing.lastName || last,
      emailVerified: true,
      enabled: true,
      attributes: { ...(existing.attributes ?? {}), partner_id: [partnerId] },
      requiredActions: ["CONFIGURE_TOTP"],
    }),
  });
  await keycloakRequest(token, `/users/${encodeURIComponent(userId)}/reset-password`, {
    method: "PUT",
    body: JSON.stringify({ type: "password", value: password, temporary: false }),
  });
  const stored = await keycloakRequest(token, `/users/${encodeURIComponent(userId)}`);
  const storedPartner = stored.attributes?.partner_id ?? [];
  if (storedPartner.length !== 1 || storedPartner[0] !== partnerId) {
    throw new Error(`Keycloak did not store partner_id for user ${userId} (got ${JSON.stringify(storedPartner)}); ` +
      "the realm user profile must declare partner_id, as scripts/lib/ensure-dev-directory.mjs does (#480).");
  }
}

function makeZip(entries) {
  const localParts = [];
  const centralParts = [];
  let offset = 0;
  for (const { name, data } of entries) {
    const nameBytes = Buffer.from(name, "utf8");
    const body = Buffer.isBuffer(data) ? data : Buffer.from(data, "utf8");
    const checksum = crc32(body) >>> 0;
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0, 6);
    local.writeUInt16LE(0, 8);
    local.writeUInt16LE(0, 10);
    local.writeUInt16LE(0x21, 12);
    local.writeUInt32LE(checksum, 14);
    local.writeUInt32LE(body.length, 18);
    local.writeUInt32LE(body.length, 22);
    local.writeUInt16LE(nameBytes.length, 26);
    local.writeUInt16LE(0, 28);
    localParts.push(local, nameBytes, body);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0);
    central.writeUInt16LE(20, 4);
    central.writeUInt16LE(20, 6);
    central.writeUInt16LE(0, 8);
    central.writeUInt16LE(0, 10);
    central.writeUInt16LE(0, 12);
    central.writeUInt16LE(0x21, 14);
    central.writeUInt32LE(checksum, 16);
    central.writeUInt32LE(body.length, 20);
    central.writeUInt32LE(body.length, 24);
    central.writeUInt16LE(nameBytes.length, 28);
    central.writeUInt16LE(0, 30);
    central.writeUInt16LE(0, 32);
    central.writeUInt16LE(0, 34);
    central.writeUInt16LE(0, 36);
    central.writeUInt32LE(0, 38);
    central.writeUInt32LE(offset, 42);
    centralParts.push(central, nameBytes);
    offset += 30 + nameBytes.length + body.length;
  }
  const centralSize = centralParts.reduce((total, part) => total + part.length, 0);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(0, 4);
  end.writeUInt16LE(0, 6);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(centralSize, 12);
  end.writeUInt32LE(offset, 16);
  end.writeUInt16LE(0, 20);
  return Buffer.concat([...localParts, ...centralParts, end]);
}

const lit = (typeName, value) => ({ typeName, expression: { type: "Literal", value } });
const outRef = (typeName) => ({ typeName, memoryReference: {} });
const customProperties = { canStartWorkflow: false, runAsynchronously: false };

function platformInputs(activity) {
  return {
    id: activity.id,
    name: activity.name,
    type: activity.type,
    version: 1,
    ...(activity.inputs ?? {}),
  };
}

function platformHumanTask(id, name, formKey, outcomes, assignment) {
  const inputs = {
    taskName: lit("String", name),
    formKey: lit("String", formKey),
    allowedOutcomes: lit("String[]", outcomes),
    ...(assignment.assignee ? { assigneeId: lit("Guid", assignment.assignee) } : {}),
    ...(assignment.role ? { assignmentRole: lit("String", assignment.role) } : {}),
    ...(assignment.rule ? { assignmentRule: lit("String", assignment.rule) } : {}),
  };
  return platformInputs({
    id,
    name,
    type: "EgxGenesis.Modules.Workflows.HumanTaskActivity",
    inputs,
  });
}

const literalRule = (value) => JSON.stringify({ lit: { t: "string", v: value } });

function platformUpdateRecord(id, name, data) {
  return platformInputs({
    id,
    name,
    type: "EgxGenesis.Modules.Workflows.UpdateRecordActivity",
    inputs: {
      entity: lit("String", ENTITY),
      data: lit("Object", data),
    },
  });
}

function platformRunDataOperation(id, operationKey, inputMap = {}) {
  return platformInputs({
    id,
    name: `Run ${operationKey}`,
    type: "EgxGenesis.Modules.Workflows.RunDataOperationActivity",
    inputs: {
      dataOperationKey: lit("String", operationKey),
      inputs: lit("Object", inputMap),
    },
  });
}

function disclosureAssignments(people, allRequester) {
  return {
    submit: { rule: "requester" },
    company: allRequester ? { rule: "requester" } : { rule: "user", assignee: people.approver.id },
    examiner: allRequester ? { rule: "requester" } : { rule: "user", assignee: people.examiner.id },
  };
}

function platformDisclosureWorkflow(workflowKey, people, { allRequester = false } = {}) {
  const assign = disclosureAssignments(people, allRequester);
  const activities = [
    platformHumanTask("submit", "Submit disclosure", "disclosure.start", ["Submit"], assign.submit),
    platformHumanTask("company", "Company approval", "disclosure.review", ["Accept"], assign.company),
    platformHumanTask("examiner", "Examiner review", "disclosure.review", ["Accept"], assign.examiner),
    platformUpdateRecord("completed", "Set Completed", { status: literalRule("Completed") }),
    { id: "end", name: "Done", type: "Elsa.Finish", version: 1 },
  ];
  const connections = [
    ["submit", "Submit", "company"],
    ["company", "Accept", "examiner"],
    ["examiner", "Accept", "completed"],
    ["completed", "Done", "end"],
  ].map(([from, port, to]) => ({ source: { activity: from, port }, target: { activity: to } }));
  return { type: "Elsa.Flowchart", version: 1, name: workflowKey, variables: [], activities, connections };
}

function platformDataSyncWorkflow(workflowKey) {
  return {
    type: "Elsa.Flowchart",
    version: 1,
    name: workflowKey,
    variables: [],
    activities: [
      platformRunDataOperation("echo", "pg.echo", { value: "RecordId" }),
      platformUpdateRecord("synced", "Sync result", {
        status: JSON.stringify({ field: "status" }),
        echoed: JSON.stringify({ field: "echoed" }),
      }),
    ],
    connections: [],
  };
}

function platformIncidentWorkflow(workflowKey) {
  return {
    type: "Elsa.Flowchart",
    version: 1,
    name: workflowKey,
    variables: [],
    activities: [
      platformRunDataOperation("uncertain", "pg.uncertain"),
      platformUpdateRecord("resolved", "Set Resolved", { status: literalRule("Resolved") }),
    ],
    connections: [],
  };
}

// The executable Elsa forms: Json materializer shapes. The inputs/outputs use the Studio
// serialization (String[] literal JSON, Dictionary/Output references).
function elsaHumanTask(id, name, formKey, outcomes, assignment) {
  return {
    id,
    name,
    type: "EgxGenesis.Modules.Workflows.HumanTaskActivity",
    nodeId: null,
    version: 1,
    metadata: {},
    taskName: lit("String", name),
    formKey: lit("String", formKey),
    outcome: outRef("String"),
    recordId: null,
    assigneeId: assignment.assignee ? lit("Guid", assignment.assignee) : null,
    completedAt: outRef("DateTimeOffset"),
    completedBy: outRef("Guid"),
    distinctFrom: null,
    assignmentRole: assignment.role ? lit("String", assignment.role) : null,
    assignmentRule: assignment.rule ? lit("String", assignment.rule) : null,
    escalationRole: null,
    allowedOutcomes: lit("String[]", JSON.stringify(outcomes)),
    customProperties,
  };
}

function elsaUpdateRecord(id, name, data) {
  return {
    id,
    name,
    type: "EgxGenesis.Modules.Workflows.UpdateRecordActivity",
    nodeId: null,
    version: 1,
    metadata: {},
    entity: lit("String", ENTITY),
    data: lit("Object", data),
    customProperties,
  };
}

function elsaRunDataOperation(id, operationKey, inputMap = {}) {
  return {
    id,
    name: `Run ${operationKey}`,
    type: "EgxGenesis.Modules.Workflows.RunDataOperationActivity",
    nodeId: null,
    version: 1,
    metadata: {},
    dataOperationKey: lit("String", operationKey),
    inputs: lit("Object", inputMap),
    outputs: outRef("Dictionary"),
    customProperties,
  };
}

function elsaFinish(id) {
  return {
    id,
    name: "Done",
    type: "Elsa.Finish",
    nodeId: null,
    version: 1,
    metadata: {},
    customProperties,
  };
}

function elsaFlowchart(workflowKey, people, { allRequester = false } = {}) {
  const assign = disclosureAssignments(people, allRequester);
  const activities = [
    elsaHumanTask("submit", "Submit disclosure", "disclosure.start", ["Submit"], assign.submit),
    elsaHumanTask("company", "Company approval", "disclosure.review", ["Accept"], assign.company),
    elsaHumanTask("examiner", "Examiner review", "disclosure.review", ["Accept"], assign.examiner),
    elsaUpdateRecord("completed", "Set Completed", { status: literalRule("Completed") }),
    elsaFinish("end"),
  ];
  const connections = [
    ["submit", "Submit", "company"],
    ["company", "Accept", "examiner"],
    ["examiner", "Accept", "completed"],
    ["completed", "Done", "end"],
  ].map(([from, port, to]) => ({
    source: { port, activity: from },
    target: { activity: to },
    vertices: [],
  }));
  return {
    id: `${workflowKey}-flow`,
    name: workflowKey,
    type: "Elsa.Flowchart",
    version: 1,
    metadata: {},
    start: "submit",
    variables: [],
    activities,
    connections,
    customProperties: { ...customProperties, notFoundConnections: [] },
  };
}

function elsaSequence(workflowKey, operations) {
  return {
    id: `${workflowKey}-seq`,
    name: workflowKey,
    type: "Elsa.Sequence",
    version: 1,
    metadata: {},
    variables: [],
    activities: operations,
  };
}

async function signInAs(user, options = {}) {
  return signIn(state.appOrigin, user.email, user.password, options);
}

let tcpServer;
let targetCalls = 0;
let cleanupTasks = [];

function pgParameter(name, value) {
  const n = Buffer.from(name, "utf8");
  const v = Buffer.from(value, "utf8");
  const length = 4 + n.length + 1 + v.length + 1;
  const message = Buffer.alloc(1 + length);
  message[0] = 0x53; // ParameterStatus
  message.writeInt32BE(length, 1);
  n.copy(message, 5);
  message[5 + n.length] = 0;
  v.copy(message, 6 + n.length);
  message[6 + n.length + v.length] = 0;
  return message;
}

async function startFaultyServer() {
  const ready = Buffer.concat([
    Buffer.from([0x52, 0, 0, 0, 8, 0, 0, 0, 0]), // AuthenticationOk
    pgParameter("server_version", "16.0"),
    pgParameter("server_encoding", "UTF8"),
    pgParameter("client_encoding", "UTF8"),
    pgParameter("standard_conforming_strings", "on"),
    pgParameter("integer_datetimes", "on"),
    Buffer.from([0x4b, 0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 2]), // BackendKeyData
    Buffer.from([0x5a, 0, 0, 0, 5, 0x49]), // ReadyForQuery
  ]);
  tcpServer = net.createServer((socket) => {
    socket.on("error", () => {});
    // Accept the PostgreSQL handshake and ReadyForQuery, then drop the connection on the
    // first SQL request. Count targetCalls at the request, not the TCP socket, because the
    // driver can open more than one socket for one connector invocation.
    let sslDeclined = false;
    let handshakeDone = false;
    let pending = Buffer.alloc(0);
    socket.on("data", (chunk) => {
      if (handshakeDone) {
        targetCalls += 1;
        socket.destroy();
        return;
      }
      pending = Buffer.concat([pending, chunk]);
      while (pending.length >= 4) {
        const length = pending.readInt32BE(0);
        if (length < 4 || pending.length < length) return;
        const code = pending.length >= 8 ? pending.readInt32BE(4) : 0;
        if (!sslDeclined && length === 8 && code === 80877103) {
          sslDeclined = true;
          pending = pending.subarray(8);
          socket.write("N");
          continue;
        }
        pending = pending.subarray(length);
        handshakeDone = true;
        socket.write(ready);
        if (pending.length > 0) {
          targetCalls += 1;
          socket.destroy();
        }
        return;
      }
    });
  });
  await new Promise((resolve, reject) => {
    tcpServer.once("error", reject);
    tcpServer.listen(0, "127.0.0.1", resolve);
  });
  return tcpServer.address().port;
}

const state = {};

async function setupDemo() {
  const runId = `${Date.now().toString(36)}${randomBytes(2).toString("hex")}`;
  const slug = `apidemo-${runId}`;
  const appOrigin = `${platformUrl.protocol}//${slug}.${platformUrl.hostname}${platformUrl.port ? `:${platformUrl.port}` : ""}`;
  const faultPort = await startFaultyServer();
  state.runId = runId;
  state.slug = slug;
  state.appOrigin = appOrigin;

  const openbao = await fetch("http://127.0.0.1:8200/v1/sys/health").catch(() => null);
  if (!openbao || !openbao.ok) {
    throw new Error("OpenBao secret store is not reachable at http://127.0.0.1:8200. Start it with: "
      + "docker compose --profile openbao up -d --wait --no-recreate openbao (scripts/try-it.sh does not start it).");
  }

  const admin = await signIn(platformOrigin, adminUsername, adminPassword);
  cleanupTasks.push(() => admin.context.dispose());
  state.admin = admin;

  const adminCsrf = await csrf(admin.context, platformOrigin);
  const created = await sendJson(admin.context, "POST", `${platformOrigin}/api/admin/applications`,
    { slug, name: "API Demo" }, adminCsrf);
  const createdBody = await created.text();
  assert.equal(created.status(), 201, `create application: ${redact(createdBody)}`);
  state.applicationId = JSON.parse(createdBody).id;

  const dataSources = [
    {
      key: "pg", name: "Demo PostgreSQL", kind: "postgres", mode: "read_only", isProduction: false,
      secret: postgresSecret, allowedHosts: ["127.0.0.1/32"],
      settings: { host: "127.0.0.1", port: 5432, database: "egx_genesis_try", username: "egx_app" },
    },
    {
      key: "faulty", name: "Faulty target", kind: "postgres", mode: "read_write", isProduction: false,
      secret: faultySecret, allowedHosts: ["127.0.0.1/32"],
      settings: { host: "127.0.0.1", port: faultPort, database: "demo", username: "demo" },
    },
  ];
  for (const source of dataSources) {
    const response = await sendJson(admin.context, "POST", `${platformOrigin}/api/admin/data-sources`,
      { applicationId: state.applicationId, ...source }, await csrf(admin.context, platformOrigin));
    const text = await response.text();
    if (response.status() === 503 && text.includes("secret_store_unavailable")) {
      throw new Error("OpenBao secret store is not reachable. Start it with: "
        + "docker compose --profile openbao up -d --wait --no-recreate openbao.");
    }
    assert.equal(response.status(), 201, `create Data Source ${source.key}: ${response.status()} ${redact(text)}`);
    assert.equal(text.includes(source.secret), false, "Data Source response must not return the secret");
  }

  const partnerEmail = `partner.admin.${runId}@partner.example`;
  const partnerResponse = await sendJson(admin.context, "POST", `${platformOrigin}/api/admin/partners`,
    { name: `API Demo Partner ${runId}`, administratorEmail: partnerEmail }, await csrf(admin.context, platformOrigin));
  const partnerBody = await partnerResponse.text();
  assert.equal(partnerResponse.status(), 201, `create Partner: ${partnerResponse.status()} ${redact(partnerBody)}`);
  const partner = JSON.parse(partnerBody);
  state.partnerId = partner.id;

  const keycloak = await keycloakAdminToken();
  const partnerAdminPassword = "partner-admin-dev-only";
  await configurePartnerUser(keycloak, partner.administrator.id, partner.id, partnerAdminPassword, "Partner", "Admin");
  const partnerAdmin = await signIn(appOrigin, partnerEmail, partnerAdminPassword);
  cleanupTasks.push(() => partnerAdmin.context.dispose());
  assert.ok(partnerAdmin.totpKey, "Partner administrator did not enrol TOTP");

  const people = {
    preparer: {
      email: `preparer.${runId}@partner.example`, password: "preparer-dev-only",
      roles: [ROLES.preparer, ROLES.operator],
    },
    approver: {
      email: `approver.${runId}@partner.example`, password: "approver-dev-only",
      roles: [ROLES.approver, ROLES.operator],
    },
    examiner: {
      email: `examiner.${runId}@partner.example`, password: "examiner-dev-only",
      roles: [ROLES.examiner],
    },
  };
  for (const [name, person] of Object.entries(people)) {
    const invited = await sendJson(partnerAdmin.context, "POST",
      `${appOrigin}/api/partners/${partner.id}/users`, { email: person.email },
      await csrf(partnerAdmin.context, appOrigin));
    const inviteBody = await invited.text();
    assert.equal(invited.status(), 201, `invite ${name}: ${invited.status()} ${redact(inviteBody)}`);
    person.id = JSON.parse(inviteBody).id;
    await configurePartnerUser(keycloak, person.id, partner.id, person.password, name[0].toUpperCase() + name.slice(1), "Demo");
  }

  state.people = people;

  const wfDisclosure = `demo-disclosure-${runId}`;
  const wfDataSync = `demo-data-sync-${runId}`;
  const wfIncident = `demo-incident-${runId}`;
  state.workflows = { disclosure: wfDisclosure, dataSync: wfDataSync, incident: wfIncident };

  const definitions = {
    DataModel: {
      [ENTITY]: {
        fields: [
          { name: "title", type: "string", required: true },
          { name: "amount", type: "decimal", precision: 18, scale: 2 },
          { name: "status", type: "string" },
          { name: "echoed", type: "string" },
        ],
      },
    },
    Form: {
      "disclosure.start": {
        display: "form", entity: ENTITY, components: [
          { type: "textfield", input: true, key: "title", label: "Title", validate: { required: true } },
          { type: "number", input: true, key: "amount", label: "Amount" },
        ],
      },
      "disclosure.review": {
        display: "form", entity: ENTITY, components: [
          { type: "textfield", input: true, key: "title", label: "Title", validate: { required: true } },
          { type: "number", input: true, key: "amount", label: "Amount" },
        ],
      },
    },
    DataOperation: {
      "pg.echo": {
        dataSource: "pg",
        kind: "sql",
        sql: "select json_build_object('status', json_build_object('t','string','v','Synced from PostgreSQL'), 'echoed', json_build_object('t','string','v', cast(:value as text)))::text as record_json",
        inputs: [{ name: "value", type: "string" }],
        outputs: [{ name: "Record", type: "string", column: "record_json" }],
        readOnly: true,
        idempotent: true,
        timeoutSeconds: 10,
        maxRows: 1,
      },
      "pg.uncertain": {
        dataSource: "faulty",
        kind: "sql",
        sql: "select 1",
        inputs: [],
        outputs: [],
        readOnly: false,
        idempotent: false,
        timeoutSeconds: 5,
        maxRows: 1,
      },
    },
    WorkflowPlatform: {
      [wfDisclosure]: platformDisclosureWorkflow(wfDisclosure, people),
      [wfDataSync]: platformDataSyncWorkflow(wfDataSync),
      [wfIncident]: platformIncidentWorkflow(wfIncident),
    },
    EntryPoint: {
      disclosure: { formKey: "disclosure.start", workflowKey: wfDisclosure, recordEntity: ENTITY },
      "data-sync": { formKey: "disclosure.start", workflowKey: wfDataSync, recordEntity: ENTITY },
      "incident-sync": { formKey: "disclosure.start", workflowKey: wfIncident, recordEntity: ENTITY },
    },
    Endpoint: {
      "disclosure.start": {
        method: "POST", path: "disclosures", mode: "start",
        target: { workflowKey: wfDisclosure, entryPointKey: "disclosure" }, async: false, idempotent: true,
      },
      "disclosure-step-submit": {
        method: "POST", path: "disclosures/{id:guid}/submit", mode: "step",
        target: { workflowKey: wfDisclosure, activityId: "submit", action: "Submit", formKey: "disclosure.start", formVersion: "1" },
        async: false, idempotent: true,
      },
      "disclosure-step-approve": {
        method: "POST", path: "disclosures/{id:guid}/approve", mode: "step",
        target: { workflowKey: wfDisclosure, activityId: "company", action: "Accept", formKey: "disclosure.review", formVersion: "1" },
        async: false, idempotent: true,
      },
      "disclosure-step-accept": {
        method: "POST", path: "disclosures/{id:guid}/accept", mode: "step",
        target: { workflowKey: wfDisclosure, activityId: "examiner", action: "Accept", formKey: "disclosure.review", formVersion: "1" },
        async: false, idempotent: true,
      },
      "records.get": {
        method: "GET", path: "disclosures/{id:guid}", mode: "records",
        target: { entity: ENTITY, operation: "get" }, async: false,
      },
      "records.list": {
        method: "GET", path: "disclosures", mode: "records",
        target: { entity: ENTITY, operation: "list" }, async: false,
      },
      "data-sync": {
        method: "POST", path: "data-operations/sync", mode: "workflow",
        target: { workflow: "data-sync" }, async: false, idempotent: true,
      },
      "incident.start": {
        method: "POST", path: "incidents", mode: "start",
        target: { workflowKey: wfIncident, entryPointKey: "incident-sync" }, async: false, idempotent: true,
      },
    },
    RolePermissions: {
      [ROLES.preparer]: {
        permissions: [
          { action: "view", entity: "Form" },
          { action: "start", entity: "Workflow", field: wfDisclosure },
          { action: "invoke", entity: "disclosure.start" },
          { action: "invoke", entity: "disclosure-step-submit" },
          { action: "invoke", entity: "records.get" },
          { action: "invoke", entity: "records.list" },
          { action: "create", entity: ENTITY },
          { action: "read", entity: ENTITY },
          { action: "write", entity: ENTITY },
          ...["title", "amount", "status", "echoed"].flatMap((field) => [
            { action: "read", entity: ENTITY, field },
            { action: "write", entity: ENTITY, field },
          ]),
        ],
      },
      [ROLES.approver]: {
        permissions: [
          { action: "view", entity: "Form" },
          { action: "invoke", entity: "disclosure-step-approve" },
          { action: "invoke", entity: "records.get" },
          { action: "read", entity: ENTITY },
          ...["title", "amount", "status", "echoed"].map((field) => ({ action: "read", entity: ENTITY, field })),
        ],
      },
      [ROLES.examiner]: {
        permissions: [
          { action: "view", entity: "Form" },
          { action: "invoke", entity: "disclosure-step-accept" },
          { action: "invoke", entity: "records.get" },
          { action: "read", entity: ENTITY },
          ...["title", "amount", "status", "echoed"].map((field) => ({ action: "read", entity: ENTITY, field })),
        ],
      },
      [ROLES.operator]: {
        permissions: [
          { action: "view", entity: "Form" },
          { action: "start", entity: "Workflow", field: wfDisclosure },
          { action: "start", entity: "Workflow", field: wfDataSync },
          { action: "start", entity: "Workflow", field: wfIncident },
          ...["disclosure.start", "disclosure-step-submit", "disclosure-step-approve",
            "disclosure-step-accept", "records.get", "records.list", "data-sync", "incident.start"]
            .map((endpoint) => ({ action: "invoke", entity: endpoint })),
          { action: "create", entity: ENTITY },
          { action: "read", entity: ENTITY },
          { action: "write", entity: ENTITY },
          ...["title", "amount", "status", "echoed"].flatMap((field) => [
            { action: "read", entity: ENTITY, field },
            { action: "write", entity: ENTITY, field },
          ]),
        ],
      },
      [ROLES.workflow]: {
        permissions: Object.values([wfDisclosure, wfDataSync, wfIncident]).flatMap((workflowKey) => [
          { action: "read", entity: ENTITY, grantee: `workflow:${workflowKey}` },
          { action: "read", entity: ENTITY, field: "status", grantee: `workflow:${workflowKey}` },
          { action: "write", entity: ENTITY, field: "status", grantee: `workflow:${workflowKey}` },
          { action: "read", entity: ENTITY, field: "echoed", grantee: `workflow:${workflowKey}` },
          { action: "write", entity: ENTITY, field: "echoed", grantee: `workflow:${workflowKey}` },
        ]),
      },
    },
  };

  const saveDefinition = async (targetSlug, kind, key, content) => {
    const response = await sendJson(admin.context, "PUT",
      `${platformOrigin}/api/design/applications/${targetSlug}/definitions/${kind}/${encodeURIComponent(key)}`,
      { expectedRevision: 0, content: JSON.stringify(content) }, await csrf(admin.context, platformOrigin));
    assert.equal(response.status(), 200,
      `save ${kind}/${key}: ${response.status()} ${redact(await response.text())}`);
  };

  for (const [kind, entries] of Object.entries(definitions)) {
    if (kind === "WorkflowPlatform") continue;
    for (const [key, content] of Object.entries(entries)) await saveDefinition(slug, kind, key, content);
  }
  for (const [key, content] of Object.entries(definitions.WorkflowPlatform)) {
    await saveDefinition(slug, "Workflow", key, content);
  }

  // The Elsa Definition Versions travel through the package import route (#225): the package
  // pins every Definition Version and the three executable Workflows; the Worker publishes
  // the Elsa rows. Import stays inactive here, and Publish below creates the active Release
  // with its OpenAPI document and runtime pins.
  const packageDefinitions = [
    ...Object.entries(definitions.DataModel).map(([key, content]) => ({ kind: "DataModel", key, content })),
    ...Object.entries(definitions.Form).map(([key, content]) => ({ kind: "Form", key, content })),
    ...Object.entries(definitions.DataOperation).map(([key, content]) => ({ kind: "DataOperation", key, content })),
    ...Object.entries(definitions.EntryPoint).map(([key, content]) => ({ kind: "EntryPoint", key, content })),
    ...Object.entries(definitions.Endpoint).map(([key, content]) => ({ kind: "Endpoint", key, content })),
    ...Object.entries(definitions.RolePermissions).map(([key, content]) => ({ kind: "RolePermissions", key, content })),
    { kind: "Workflow", key: wfDisclosure, content: elsaFlowchart(wfDisclosure, people) },
    { kind: "Workflow", key: wfDataSync, content: elsaSequence(wfDataSync, [
      elsaRunDataOperation("echo", "pg.echo", { value: "RecordId" }),
      elsaUpdateRecord("synced", "Sync result", {
        status: JSON.stringify({ field: "status" }),
        echoed: JSON.stringify({ field: "echoed" }),
      }),
    ]) },
    { kind: "Workflow", key: wfIncident, content: elsaSequence(wfIncident, [
      elsaRunDataOperation("uncertain", "pg.uncertain"),
      elsaUpdateRecord("resolved", "Set Resolved", { status: literalRule("Resolved") }),
    ]) },
  ];
  const manifest = {
    packageVersion: 1,
    application: { key: slug, name: "API Demo" },
    releaseNo: 1,
    definitions: packageDefinitions.map(({ kind, key }) => ({ kind, key, version: 1 })),
    workflows: [],
    plugins: [],
    contentSha256: "0".repeat(64),
  };
  const entries = [{ name: "manifest.json", data: JSON.stringify(manifest) }];
  for (const definition of packageDefinitions) {
    entries.push({
      name: `definitions/${definition.kind}/${definition.key}.json`,
      data: JSON.stringify(definition.content),
    });
  }
  const zip = makeZip(entries);
  const imported = await admin.context.post(
    `${platformOrigin}/api/admin/applications/${state.applicationId}/packages/import`,
    {
      headers: { "x-csrf-token": await csrf(admin.context, platformOrigin) },
      multipart: {
        package: { name: "package.zip", mimeType: "application/zip", buffer: zip },
        dataSources: JSON.stringify({ pg: "pg", faulty: "faulty" }),
        publish: "false",
      },
    });
  const importBody = await imported.text();
  assert.equal(imported.status(), 201,
    `package import: ${imported.status()} ${redact(importBody)}`);
  assert.equal(JSON.parse(importBody).active, false);

  const published = await sendJson(admin.context, "POST",
    `${platformOrigin}/api/design/applications/${slug}/publish`, {}, await csrf(admin.context, platformOrigin));
  const publishBody = await published.text();
  assert.equal(published.status(), 200,
    `publish: ${published.status()} ${redact(publishBody)}`);
  const releaseNo = JSON.parse(publishBody).release;
  assert.ok(Number.isInteger(releaseNo) && releaseNo >= 1, `publish returned release ${publishBody}`);

  // Roles exist once the Release's RolePermissions materialise at Publish.
  for (const person of Object.values(people)) {
    const membership = await sendJson(admin.context, "PUT",
      `${platformOrigin}/api/admin/applications/${slug}/memberships/${person.id}`,
      { creator: false, reviewer: false }, await csrf(admin.context, platformOrigin));
    assert.equal(membership.status(), 204, `grant membership: ${membership.status()} ${redact(await membership.text())}`);
    for (const role of person.roles) {
      const granted = await sendJson(admin.context, "PUT",
        `${platformOrigin}/api/admin/applications/${slug}/roles/${encodeURIComponent(role)}/grants/user/${person.id}`,
        undefined, await csrf(admin.context, platformOrigin));
      assert.equal(granted.status(), 204, `grant role ${role}: ${granted.status()} ${redact(await granted.text())}`);
    }
  }

  // Enrol each of the three Partner users in TOTP with their first real login. The token tests
  // sign in a second time for the OTP step; cookie-session routes use these sessions.
  for (const [name, person] of Object.entries(people)) {
    const session = await signInAs(person);
    assert.ok(session.totpKey, `${name} did not enrol TOTP`);
    person.totpKey = session.totpKey;
    person.usedCounter = session.usedCounter;
    person.session = session;
    cleanupTasks.push(() => session.context.dispose());
  }

  // scripts/demo-api.sh uses a single token for all three steps, so it runs against a second
  // Application whose steps are all assigned to the requester (the token's holder).
  const scriptSlug = `apidemo-script-${runId}`;
  const scriptAppOrigin = `${platformUrl.protocol}//${scriptSlug}.${platformUrl.hostname}`
    + `${platformUrl.port ? `:${platformUrl.port}` : ""}`;
  const scriptCreated = await sendJson(admin.context, "POST", `${platformOrigin}/api/admin/applications`,
    { slug: scriptSlug, name: "API Demo Script" }, await csrf(admin.context, platformOrigin));
  const scriptCreatedBody = await scriptCreated.text();
  assert.equal(scriptCreated.status(), 201,
    `create script application: ${scriptCreated.status()} ${redact(scriptCreatedBody)}`);
  const scriptApplicationId = JSON.parse(scriptCreatedBody).id;
  const scriptEndpointKeys = ["disclosure.start", "disclosure-step-submit", "disclosure-step-approve",
    "disclosure-step-accept", "records.get", "records.list"];
  const scriptWf = `${wfDisclosure}-script`;
  const scriptEndpoint = Object.fromEntries(scriptEndpointKeys.map((key) => {
    const clone = JSON.parse(JSON.stringify(definitions.Endpoint[key]));
    if (clone.target?.workflowKey === wfDisclosure) clone.target.workflowKey = scriptWf;
    return [key, clone];
  }));
  const scriptDefinitions = {
    DataModel: { [ENTITY]: definitions.DataModel[ENTITY] },
    Form: definitions.Form,
    WorkflowPlatform: {
      [scriptWf]: platformDisclosureWorkflow(scriptWf, people, { allRequester: true }),
    },
    EntryPoint: {
      disclosure: { ...definitions.EntryPoint.disclosure, workflowKey: scriptWf },
    },
    Endpoint: scriptEndpoint,
    RolePermissions: {
      [ROLES.operator]: {
        permissions: definitions.RolePermissions[ROLES.operator].permissions
          .filter((permission) =>
            !(permission.action === "start" && [wfDataSync, wfIncident].includes(permission.field))
            && !(permission.action === "invoke" && ["data-sync", "incident.start"].includes(permission.entity)))
          .map((permission) => permission.action === "start" && permission.entity === "Workflow"
            && permission.field === wfDisclosure ? { ...permission, field: scriptWf } : permission),
      },
      [ROLES.workflow]: {
        permissions: definitions.RolePermissions[ROLES.workflow].permissions
          .filter((permission) => permission.grantee === `workflow:${wfDisclosure}`)
          .map((permission) => ({ ...permission, grantee: `workflow:${scriptWf}` })),
      },
    },
  };
  for (const [kind, entries] of Object.entries(scriptDefinitions)) {
    if (kind === "WorkflowPlatform") continue;
    for (const [key, content] of Object.entries(entries)) await saveDefinition(scriptSlug, kind, key, content);
  }
  for (const [key, content] of Object.entries(scriptDefinitions.WorkflowPlatform)) {
    await saveDefinition(scriptSlug, "Workflow", key, content);
  }
  const scriptPackageDefinitions = [
    ...Object.entries(scriptDefinitions.DataModel).map(([key, content]) => ({ kind: "DataModel", key, content })),
    ...Object.entries(scriptDefinitions.Form).map(([key, content]) => ({ kind: "Form", key, content })),
    ...Object.entries(scriptDefinitions.EntryPoint).map(([key, content]) => ({ kind: "EntryPoint", key, content })),
    ...Object.entries(scriptDefinitions.Endpoint).map(([key, content]) => ({ kind: "Endpoint", key, content })),
    ...Object.entries(scriptDefinitions.RolePermissions).map(([key, content]) => ({ kind: "RolePermissions", key, content })),
    { kind: "Workflow", key: scriptWf, content: elsaFlowchart(scriptWf, people, { allRequester: true }) },
  ];
  const scriptManifest = {
    packageVersion: 1,
    application: { key: scriptSlug, name: "API Demo Script" },
    releaseNo: 1,
    definitions: scriptPackageDefinitions.map(({ kind, key }) => ({ kind, key, version: 1 })),
    workflows: [],
    plugins: [],
    contentSha256: "0".repeat(64),
  };
  const scriptEntries = [{ name: "manifest.json", data: JSON.stringify(scriptManifest) }];
  for (const definition of scriptPackageDefinitions) {
    scriptEntries.push({
      name: `definitions/${definition.kind}/${definition.key}.json`,
      data: JSON.stringify(definition.content),
    });
  }
  const scriptImported = await admin.context.post(
    `${platformOrigin}/api/admin/applications/${scriptApplicationId}/packages/import`,
    {
      headers: { "x-csrf-token": await csrf(admin.context, platformOrigin) },
      multipart: {
        package: { name: "package.zip", mimeType: "application/zip", buffer: makeZip(scriptEntries) },
        publish: "false",
      },
    });
  const scriptImportedBody = await scriptImported.text();
  assert.equal(scriptImported.status(), 201,
    `script package import: ${scriptImported.status()} ${redact(scriptImportedBody)}`);
  const scriptPublished = await sendJson(admin.context, "POST",
    `${platformOrigin}/api/design/applications/${scriptSlug}/publish`, {},
    await csrf(admin.context, platformOrigin));
  const scriptPublishedBody = await scriptPublished.text();
  assert.equal(scriptPublished.status(), 200,
    `script publish: ${scriptPublished.status()} ${redact(scriptPublishedBody)}`);
  const scriptMembership = await sendJson(admin.context, "PUT",
    `${platformOrigin}/api/admin/applications/${scriptSlug}/memberships/${people.preparer.id}`,
    { creator: false, reviewer: false }, await csrf(admin.context, platformOrigin));
  assert.equal(scriptMembership.status(), 204,
    `script membership: ${scriptMembership.status()} ${redact(await scriptMembership.text())}`);
  const scriptGrant = await sendJson(admin.context, "PUT",
    `${platformOrigin}/api/admin/applications/${scriptSlug}/roles/${ROLES.operator}/grants/user/${people.preparer.id}`,
    undefined, await csrf(admin.context, platformOrigin));
  assert.equal(scriptGrant.status(), 204,
    `script role grant: ${scriptGrant.status()} ${redact(await scriptGrant.text())}`);

  state.releaseNo = releaseNo;
  state.script = { slug: scriptSlug, applicationId: scriptApplicationId, appOrigin: scriptAppOrigin };
}

test("demo_setup_creates_the_application_through_the_api", { timeout: 180_000 }, async () => {
  await setupDemo();
  const { admin, slug, applicationId } = state;

  const design = await admin.context.get(`${platformOrigin}/api/design/applications`);
  assert.equal(design.status(), 200);
  const listed = (await design.json()).applications.find((app) => app.slug === slug);
  assert.ok(listed, "Application is not listed on the design picker");
  assert.equal(listed.hasActiveRelease, true);
  assert.equal(listed.id, applicationId);

  const releases = await admin.context.get(`${platformOrigin}/api/design/applications/${slug}/releases`);
  assert.equal(releases.status(), 200);
  const releaseList = (await releases.json()).releases;
  assert.ok(releaseList.some((release) => release.releaseNo === state.releaseNo));

  for (const [kind, key] of [["DataModel", ENTITY], ["Form", "disclosure.start"], ["EntryPoint", "disclosure"],
    ["Endpoint", "disclosure.start"], ["Workflow", state.workflows.disclosure]]) {
    const active = await admin.context.get(
      `${platformOrigin}/api/design/applications/${slug}/definitions/${kind}/${encodeURIComponent(key)}/active`);
    assert.equal(active.status(), 200, `active ${kind}/${key} missing: ${active.status()}`);
  }

  const roles = await admin.context.get(`${platformOrigin}/api/admin/applications/${slug}/roles`);
  assert.equal(roles.status(), 200);
  const roleNames = (await roles.json()).roles.map((role) => role.name);
  for (const role of Object.values(ROLES)) assert.ok(roleNames.includes(role), `Role ${role} is missing`);

  const sources = await admin.context.get(`${platformOrigin}/api/admin/data-sources?applicationId=${applicationId}`);
  assert.equal(sources.status(), 200);
  const sourcesText = await sources.text();
  const items = JSON.parse(sourcesText).items;
  assert.deepEqual(items.map((item) => item.key).sort(), ["faulty", "pg"]);
  assert.equal(sourcesText.includes(postgresSecret) || sourcesText.includes(faultySecret), false,
    "Data Source list exposed a secret");

  // #485: Test reaches the target the Data Operation uses. The demo account can write and the
  // source is read-only, so that is the answer it must give.
  const tested = await sendJson(admin.context, "POST", `${platformOrigin}/api/admin/data-sources/pg/test`,
    { applicationId }, await csrf(admin.context, platformOrigin));
  assert.equal(tested.status(), 409);
  assert.deepEqual(await tested.json(), { error: "writable_account" });
});

const tokenCache = new Map();
function apiUrl(path) {
  return `${state.appOrigin}/api/runtime/${state.slug}/v1${path}`;
}

const ROLE_SCOPES = {
  preparer: ["records:read", "records:write"],
  approver: ["records:read", "records:write"],
  examiner: ["records:write"],
};

async function getToken(role, scopes = ROLE_SCOPES[role]) {
  const cacheKey = `${role}:${scopes.join(",")}`;
  if (!tokenCache.has(cacheKey)) {
    const promise = (async () => {
      const person = state.people[role];
      const session = await signInAs(person, { totpKey: person.totpKey, usedCounter: person.usedCounter });
      person.usedCounter = session.usedCounter;
      person.tokenLoginOtp = session.otpSubmitted;
      try {
        const response = await sendJson(session.context, "POST", `${state.appOrigin}/api/account/tokens`,
          {
            name: `demo-${role}-${scopes.map((scope) => scope.replace(":", "-")).join("+")}`,
            lifetimeDays: 90,
            scopes,
          },
          await csrf(session.context, state.appOrigin));
        const body = await response.text();
        if (response.status() !== 201) {
          throw new Error(`create Personal API Token for ${role}: ${response.status()} ${redact(body)}`);
        }
        const token = JSON.parse(body).token;
        secretValues.add(token);
        return token;
      } finally {
        await session.context.dispose();
      }
    })();
    tokenCache.set(cacheKey, promise);
    promise.catch(() => {});
  }
  return tokenCache.get(cacheKey);
}

let bearerContext;
async function bearerJson(token, method, url, body, idempotencyKey) {
  if (!bearerContext) {
    bearerContext = await request.newContext({ ignoreHTTPSErrors: true });
    cleanupTasks.push(() => bearerContext.dispose());
  }
  const headers = { authorization: `Bearer ${token}`, "content-type": "application/json" };
  if (idempotencyKey) headers["idempotency-key"] = idempotencyKey;
  return bearerContext.fetch(url, {
    method,
    headers,
    data: body === undefined ? undefined : JSON.stringify(body),
  });
}

async function startDisclosure(token, title, idempotencyKey, startId = crypto.randomUUID()) {
  const body = { startId, data: { title, amount: 1250000.5 } };
  const response = await bearerJson(token, "POST", apiUrl("/disclosures"), body, idempotencyKey);
  const text = await response.text();
  return { response, body, text, json: text ? JSON.parse(text) : null };
}

async function completeStep(token, recordId, path, outcome, idempotencyKey, deadlineMs = 60_000) {
  const body = { revision: 1, outcome, data: {} };
  return poll(deadlineMs, async () => {
    const response = await bearerJson(token, "POST", apiUrl(`/disclosures/${recordId}/${path}`), body, idempotencyKey);
    const text = await response.text();
    let json = null;
    try { json = text ? JSON.parse(text) : null; } catch { json = null; }
    if (response.status() === 200) return { done: true, value: { response, text, json } };
    if (response.status() === 404 || response.status() === 409) {
      return { done: false, last: `HTTP ${response.status()} ${text}` };
    }
    throw new Error(`step ${path} returned ${response.status()} ${redact(text)}`);
  }, `step ${path} on record ${recordId}`);
}

test("token_has_mfa_and_start_is_idempotent", async () => {
  const preparer = state.people.preparer;
  const enrolmentCsrf = await csrf(preparer.session.context, state.appOrigin);
  const refused = await sendJson(preparer.session.context, "POST", `${state.appOrigin}/api/account/tokens`,
    { name: "demo-enrolment-only", lifetimeDays: 90, scopes: ["records:read"] }, enrolmentCsrf);
  const refusedBody = await refused.text();
  assert.equal(refused.status(), 403, `enrolment-only token: ${refused.status()} ${redact(refusedBody)}`);
  assert.equal(JSON.parse(refusedBody).error, "mfa_required");
  const token = await getToken("preparer");
  assert.equal(preparer.tokenLoginOtp, true, "The token login did not ask for an OTP code");
  const key = `idem-start-${state.runId}`;
  const startId = crypto.randomUUID();
  const first = await startDisclosure(token, "Q3 financial statements", key, startId);
  assert.equal(first.response.status(), 202, `start: ${first.response.status()} ${redact(first.text)}`);
  assert.equal(first.json.startId, startId);
  assert.match(first.json.recordId, /^[0-9a-f-]{36}$/);
  const second = await startDisclosure(token, "Q3 financial statements", key, startId);
  assert.equal(second.response.status(), 202, `start replay: ${second.response.status()} ${redact(second.text)}`);
  assert.equal(second.text, first.text, "Idempotent replay must return the same payload");
  assert.equal(second.json.recordId, first.json.recordId);
  state.disclosureRecordId = first.json.recordId;

  const list = await bearerJson(token, "GET", apiUrl("/disclosures"));
  const listText = await list.text();
  assert.equal(list.status(), 200, `record list: ${list.status()} ${redact(listText)}`);
  const records = JSON.parse(listText);
  assert.equal(records.filter((record) => record.data?.title === "Q3 financial statements").length, 1,
    "The idempotent start created more than one Business Record");

  const readOnly = await getToken("preparer", ["records:read"]);
  const denied = await startDisclosure(readOnly, "Read-only token must not start",
    `idem-readonly-${state.runId}`);
  assert.equal(denied.response.status(), 403,
    `read-only start: ${denied.response.status()} ${redact(denied.text)}`);
  assert.equal(denied.json.code, "insufficient_scope");
  assert.ok(denied.json.detail.includes("records:write"));
  assert.equal(denied.response.headers()["www-authenticate"],
    'Bearer error="insufficient_scope", scope="records:write"');
});

test("three_people_complete_the_disclosure", { timeout: 120_000 }, async () => {
  const recordId = state.disclosureRecordId;
  assert.ok(recordId, "token_has_mfa_and_start_is_idempotent did not start a Disclosure");
  const preparer = await getToken("preparer");
  const approver = await getToken("approver");
  const examiner = await getToken("examiner");
  const submit = await completeStep(preparer, recordId, "submit", "Submit", `idem-submit-${state.runId}`);
  assert.equal(submit.json.outcome, "Submit");
  assert.ok(submit.json.revision >= 2);
  const approve = await completeStep(approver, recordId, "approve", "Accept", `idem-approve-${state.runId}`);
  assert.equal(approve.json.outcome, "Accept");
  const accept = await completeStep(examiner, recordId, "accept", "Accept", `idem-accept-${state.runId}`);
  assert.equal(accept.json.outcome, "Accept");
  const record = await poll(30_000, async () => {
    const response = await bearerJson(preparer, "GET", apiUrl(`/disclosures/${recordId}`));
    const text = await response.text();
    if (response.status() !== 200) return { done: false, last: `${response.status()} ${text}` };
    const body = JSON.parse(text);
    return body.data?.status === "Completed"
      ? { done: true, value: body }
      : { done: false, last: `status=${body.data?.status}` };
  }, "the Disclosure to reach Completed");
  assert.equal(record.data.title, "Q3 financial statements");
});

test("duplicate_acts_once_and_a_new_payload_is_422", async () => {
  const preparer = await getToken("preparer");
  const started = await startDisclosure(preparer, "Duplicate action check", `idem-dup-start-${state.runId}`);
  assert.equal(started.response.status(), 202, `start: ${started.response.status()} ${redact(started.text)}`);
  const recordId = started.json.recordId;
  const key = `idem-dup-submit-${state.runId}`;
  const first = await completeStep(preparer, recordId, "submit", "Submit", key);
  const body = { revision: 1, outcome: "Submit", data: {} };
  const replay = await bearerJson(preparer, "POST", apiUrl(`/disclosures/${recordId}/submit`), body, key);
  const replayText = await replay.text();
  assert.equal(replay.status(), 200, `replay: ${replay.status()} ${redact(replayText)}`);
  assert.equal(replayText, first.text, "Duplicate step with the same key must replay the first response");
  const reused = await bearerJson(preparer, "POST", apiUrl(`/disclosures/${recordId}/submit`),
    { revision: 1, outcome: "Submit", data: { note: "changed payload" } }, key);
  const reusedBody = await reused.text();
  assert.equal(reused.status(), 422, `reused key: ${reused.status()} ${redact(reusedBody)}`);
  assert.equal(JSON.parse(reusedBody).code, "idempotency_key_reused");
  const missingKey = await bearerJson(preparer, "POST", apiUrl(`/disclosures/${recordId}/submit`), body);
  const missingBody = await missingKey.text();
  assert.equal(missingKey.status(), 400, `missing key: ${missingKey.status()} ${redact(missingBody)}`);
  assert.equal(JSON.parse(missingBody).code, "missing_idempotency_key");
  const again = await bearerJson(preparer, "POST", apiUrl(`/disclosures/${recordId}/submit`), body,
    `idem-dup-submit-new-${state.runId}`);
  const againBody = await again.text();
  assert.equal(again.status(), 409, `second act: ${again.status()} ${redact(againBody)}`);
  assert.equal(JSON.parse(againBody).error, "out_of_order");

  const audit = await state.admin.context.get(`${platformOrigin}/api/admin/audit?event=human_task.completed&take=100`);
  assert.equal(audit.status(), 200);
  const items = (await audit.json()).items;
  assert.equal(items.filter((item) => item.details?.humanTaskId === first.json.taskId).length, 1,
    "The duplicate step wrote more than one human_task.completed audit row");
});

test("another_callers_key_does_not_replay", async () => {
  const preparer = await getToken("preparer");
  const approver = await getToken("approver");
  const key = `shared-start-key-${state.runId}`;
  const firstStart = crypto.randomUUID();
  const first = await bearerJson(preparer, "POST", apiUrl("/disclosures"),
    { startId: firstStart, data: { title: "First caller", amount: 10 } }, key);
  const firstText = await first.text();
  assert.equal(first.status(), 202, `first caller: ${first.status()} ${redact(firstText)}`);
  const firstBody = JSON.parse(firstText);
  const secondStart = crypto.randomUUID();
  const second = await bearerJson(approver, "POST", apiUrl("/disclosures"),
    { startId: secondStart, data: { title: "Second caller", amount: 20 } }, key);
  const secondText = await second.text();
  assert.equal(second.status(), 202, `second caller: ${second.status()} ${redact(secondText)}`);
  const secondBody = JSON.parse(secondText);
  assert.equal(secondBody.startId, secondStart);
  assert.notEqual(secondBody.recordId, firstBody.recordId, "Another caller's key replayed the first caller's start");
  const record = await bearerJson(approver, "GET", apiUrl(`/disclosures/${secondBody.recordId}`));
  assert.equal(record.status(), 200);
  assert.equal((await record.json()).data.title, "Second caller");
  const firstRecord = await bearerJson(approver, "GET", apiUrl(`/disclosures/${firstBody.recordId}`));
  assert.equal(firstRecord.status(), 200);
  assert.equal((await firstRecord.json()).data.title, "First caller");
});

test("data_operation_feeds_the_workflow", { timeout: 120_000 }, async (t) => {
  t.diagnostic("Oracle support is covered by ConnectorTests; this demo runs the PostgreSQL Data Operation (issue #97 permits either).");
  const preparer = state.people.preparer;
  const response = await sendJson(preparer.session.context, "POST",
    `${state.appOrigin}/api/runtime/entry-points/${encodeURIComponent("data-sync")}/start`,
    { startId: crypto.randomUUID(), data: { title: "Data operation run", amount: 5 } },
    await csrf(preparer.session.context, state.appOrigin));
  const startText = await response.text();
  assert.equal(response.status(), 202, `start data-sync: ${response.status()} ${redact(startText)}`);
  const { recordId } = JSON.parse(startText);
  assert.match(recordId, /^[0-9a-f-]{36}$/);
  const record = await poll(60_000, async () => {
    const current = await preparer.session.context.get(`${state.appOrigin}/api/records/${ENTITY}/${recordId}`);
    const text = await current.text();
    if (current.status() !== 200) return { done: false, last: `${current.status()} ${text}` };
    const body = JSON.parse(text);
    if (body.data?.status === "Synced from PostgreSQL" && body.data?.echoed === recordId) {
      return { done: true, value: body };
    }
    return { done: false, last: `status=${body.data?.status} echoed=${body.data?.echoed}` };
  }, "the Data Operation output to reach the Business Record");
  assert.equal(record.data.echoed, recordId);
  assert.equal(record.data.status, "Synced from PostgreSQL");
});

test("non_idempotent_failure_creates_an_incident_and_resolve_continues", { timeout: 150_000 }, async () => {
  const preparer = state.people.preparer;
  const start = await sendJson(preparer.session.context, "POST",
    `${state.appOrigin}/api/runtime/entry-points/${encodeURIComponent("incident-sync")}/start`,
    { startId: crypto.randomUUID(), data: { title: "Incident run", amount: 1 } },
    await csrf(preparer.session.context, state.appOrigin));
  const startText = await start.text();
  assert.equal(start.status(), 202, `start incident: ${start.status()} ${redact(startText)}`);
  const { recordId } = JSON.parse(startText);

  const incident = await poll(60_000, async () => {
    const response = await state.admin.context.get(
      `${platformOrigin}/api/admin/applications/${state.slug}/incidents?take=100`);
    if (response.status() !== 200) return { done: false, last: `incidents ${response.status()} ${await response.text()}` };
    const body = await response.json();
    const matches = body.items.filter((item) =>
      item.kind === "data_operation" && item.dataOperationKey === "pg.uncertain");
    if (matches.length === 0) return { done: false, last: "no data_operation Incident yet" };
    return { done: true, value: matches };
  }, "the data_operation Incident");
  assert.equal(incident.length, 1, "More than one Incident was opened");
  const open = incident[0];
  assert.equal(open.state, "open");
  assert.equal(open.attempt, 1, "A non-idempotent Data Operation must be called exactly once");
  assert.equal(open.detail?.outcome, "outcome_uncertain");
  assert.equal(open.detail?.errorCode, "source_error");
  assert.equal(targetCalls, 1, "The non-idempotent operation must reach the target exactly once");
  const callsAtIncident = targetCalls;

  const noReason = await sendJson(state.admin.context, "POST",
    `${platformOrigin}/api/admin/applications/${state.slug}/incidents/${open.id}/actions`,
    { action: "resolve", reason: "   " }, await csrf(state.admin.context, platformOrigin));
  const noReasonBody = await noReason.text();
  assert.equal(noReason.status(), 400, `resolve without reason: ${noReason.status()} ${redact(noReasonBody)}`);
  assert.equal(JSON.parse(noReasonBody).error, "reason_required");
  const stillOpen = await state.admin.context.get(
    `${platformOrigin}/api/admin/applications/${state.slug}/incidents?take=100`);
  assert.equal((await stillOpen.json()).items.find((item) => item.id === open.id)?.state, "open");

  const resolved = await sendJson(state.admin.context, "POST",
    `${platformOrigin}/api/admin/applications/${state.slug}/incidents/${open.id}/actions`,
    { action: "resolve", reason: "Confirmed at the source" }, await csrf(state.admin.context, platformOrigin));
  const resolvedBody = await resolved.text();
  assert.equal(resolved.status(), 200, `resolve: ${resolved.status()} ${redact(resolvedBody)}`);
  assert.equal(JSON.parse(resolvedBody).state, "closed");

  const record = await poll(90_000, async () => {
    const current = await preparer.session.context.get(`${state.appOrigin}/api/records/${ENTITY}/${recordId}`);
    const text = await current.text();
    if (current.status() !== 200) return { done: false, last: `${current.status()} ${text}` };
    const body = JSON.parse(text);
    return body.data?.status === "Resolved"
      ? { done: true, value: body }
      : { done: false, last: `status=${body.data?.status}` };
  }, "the Workflow to continue and finish after Resolve");
  assert.equal(record.data.status, "Resolved");

  const finished = await poll(60_000, async () => {
    const response = await state.admin.context.get(
      `${platformOrigin}/api/admin/applications/${state.applicationId}/instances?take=100`);
    if (response.status() !== 200) return { done: false, last: `instances ${response.status()}` };
    const body = await response.json();
    const instance = body.items.find((item) => item.recordId === recordId);
    return instance?.state === "Finished"
      ? { done: true, value: instance }
      : { done: false, last: `instance state=${instance?.state}` };
  }, "the Incident Workflow instance to finish");
  assert.equal(finished.state, "Finished");
  assert.equal(targetCalls, callsAtIncident, "Resolve must not call the non-idempotent target again");
});

test("OpenApi_lists_every_endpoint", async () => {
  const preparer = state.people.preparer;
  const docs = await preparer.session.context.get(`${state.appOrigin}/api/runtime/${state.slug}/v1/docs`);
  const html = await docs.text();
  assert.equal(docs.status(), 200, `docs page: ${docs.status()} ${redact(html)}`);
  assert.ok(html.includes(`/api/runtime/${state.slug}/v1/openapi.json`), "docs page does not point at openapi.json");
  assert.match(html, /<title>[^<]*API v1<\/title>/);

  const response = await preparer.session.context.get(`${state.appOrigin}/api/runtime/${state.slug}/v1/openapi.json`);
  const raw = await response.text();
  assert.equal(response.status(), 200, `openapi.json: ${response.status()} ${redact(raw)}`);
  const document = JSON.parse(raw);
  assert.equal(document.components.securitySchemes.RuntimeBearer.scheme, "bearer");
  const paths = document.paths;
  for (const [path, method] of [
    ["/disclosures", "post"],
    ["/disclosures/{id}/submit", "post"],
    ["/disclosures/{id}/approve", "post"],
    ["/disclosures/{id}/accept", "post"],
    ["/data-operations/sync", "post"],
    ["/incidents", "post"],
  ]) {
    assert.ok(paths[path]?.[method], `OpenAPI is missing ${method.toUpperCase()} ${path}`);
  }
  const startProperties = paths["/disclosures"].post.requestBody.content["application/json"].schema.properties;
  assert.ok(startProperties.startId && startProperties.data, "OpenAPI start schema lacks startId/data");
  const stepProperties = paths["/disclosures/{id}/submit"].post.requestBody.content["application/json"].schema.properties;
  assert.ok(stepProperties.revision && stepProperties.outcome && stepProperties.data,
    "OpenAPI step schema lacks revision/outcome/data");
  assert.equal(paths["/data-operations/sync"].post.operationId, "data-sync");
});

function runDemoScript(env) {
  const script = fileURLToPath(new URL("../../scripts/demo-api.sh", import.meta.url));
  const root = fileURLToPath(new URL("../..", import.meta.url));
  return new Promise((resolve) => {
    const child = spawn("bash", [script], {
      cwd: root,
      env: { ...process.env, ...(config.caFile ? { CURL_CA_BUNDLE: config.caFile } : {}), ...env },
    });
    let stdout = "";
    let stderr = "";
    const timer = setTimeout(() => child.kill("SIGKILL"), 120_000);
    timer.unref();
    child.stdout.on("data", (chunk) => { stdout += chunk; });
    child.stderr.on("data", (chunk) => { stderr += chunk; });
    child.on("close", (code) => {
      clearTimeout(timer);
      resolve({ code, stdout, stderr });
    });
  });
}

test("token_and_secrets_never_appear_in_output", { timeout: 120_000 }, async () => {
  const preparer = state.people.preparer;
  const scriptOrigin = state.script.appOrigin;
  const session = await signIn(scriptOrigin, preparer.email, preparer.password,
    { totpKey: preparer.totpKey, usedCounter: preparer.usedCounter });
  preparer.usedCounter = session.usedCounter;
  let token;
  try {
    const response = await sendJson(session.context, "POST", `${scriptOrigin}/api/account/tokens`,
      { name: "demo-script", lifetimeDays: 90, scopes: ["records:write"] },
      await csrf(session.context, scriptOrigin));
    const body = await response.text();
    assert.equal(response.status(), 201, `create script token: ${response.status()} ${redact(body)}`);
    token = JSON.parse(body).token;
  } finally {
    await session.context.dispose();
  }
  secretValues.add(token);
  const ok = await runDemoScript({
    EGX_BASE_URL: scriptOrigin, EGX_TOKEN: token, EGX_APP_SLUG: state.script.slug,
  });
  const okOutput = `${ok.stdout}\n${ok.stderr}`;
  assert.equal(ok.code, 0, `demo-api.sh failed with exit ${ok.code}: ${redact(okOutput).slice(0, 800)}`);
  assert.equal((ok.stdout.match(/^revision=[0-9]+$/gm) ?? []).length, 3,
    `demo-api.sh must print 3 revision lines, got:\n${redact(ok.stdout)}`);
  assert.equal((ok.stdout.match(/^openapi=https?:\/\//gm) ?? []).length, 1, "demo-api.sh must print one openapi URL");
  assert.equal((ok.stdout.match(/^docs=https?:\/\//gm) ?? []).length, 1, "demo-api.sh must print one docs URL");
  const apiBase = `${scriptOrigin}/api/runtime/${state.script.slug}/v1`;
  assert.ok(ok.stdout.includes(`openapi=${apiBase}/openapi.json`), "demo-api.sh printed the wrong openapi URL");
  assert.ok(ok.stdout.includes(`docs=${apiBase}/docs`), "demo-api.sh printed the wrong docs URL");

  const badToken = `${token}x`;
  const bad = await runDemoScript({
    EGX_BASE_URL: scriptOrigin, EGX_TOKEN: badToken, EGX_APP_SLUG: state.script.slug,
  });
  assert.notEqual(bad.code, 0, "demo-api.sh must fail with an invalid token");
  const badOutput = `${bad.stdout}\n${bad.stderr}`;
  const everything = [captured.join(""), okOutput, badOutput].join("\n");
  for (const secret of secretValues) {
    assert.equal(everything.includes(secret), false, "A token, Data Source secret or TOTP key appeared in output");
  }
  assert.equal(everything.includes(badToken), false, "demo-api.sh echoed the invalid token");
});

test("api_demo_uses_only_product_routes", async () => {
  const demoPath = fileURLToPath(new URL("./api-demo.mjs", import.meta.url));
  const scriptPath = fileURLToPath(new URL("../../scripts/demo-api.sh", import.meta.url));
  const demo = readFileSync(demoPath, "utf8");
  const script = readFileSync(scriptPath, "utf8");

  const forbidden = [
    { name: "ps" + "ql client", pattern: new RegExp("\\bps" + "ql\\b", "i") },
    {
      name: "database driver",
      pattern: new RegExp("\\bNp" + "gsql\\b|(?:require|from)\\s*\\(?\\s*[\"']"
        + "(?:pg|post" + "gres|mysql2?|mssql|oracledb|better-sqlite3)[\"']|new\\s+(?:Pool|"
        + "Client)\\s*\\(", "i"),
    },
    { name: "internal route", pattern: new RegExp("/" + "intern" + "al/", "i") },
    {
      name: "database command",
      pattern: new RegExp("docker\\s+compose\\s+exec|PG" + "PASSWORD|DATA" + "BASE_URL|post"
        + "gres(?:ql)?:\\/\\/", "i"),
    },
    {
      name: "write SQL",
      pattern: new RegExp("\\b(?:insert\\s+into|update\\s+[a-z_]+\\s+set|del" + "ete\\s+from|"
        + "truncate\\s+table|drop\\s+table|create\\s+table|alter\\s+table)\\b", "i"),
    },
  ];
  const sqlWord = new RegExp("\\b" + "sel" + "ect\\b", "i");
  function violations(file, text) {
    const found = [];
    for (const { name, pattern } of forbidden) {
      if (pattern.test(text)) found.push(`${file}: ${name}`);
    }
    text.split("\n").forEach((line, index) => {
      if (sqlWord.test(line) && !/^\s*sql:\s*["'`]sel/i.test(line)) {
        found.push(`${file}:${index + 1}: SQL outside a Data Operation definition`);
      }
    });
    return found;
  }

  assert.ok(demo.includes("api/design/applications"), "api-demo.mjs does not use the design product routes");
  assert.ok(script.includes("--config -"), "demo-api.sh must pass the token through a curl config on stdin");
  assert.ok(!/Authorization: Bearer \$EGX_TOKEN["']?\s*$/.test(script), "demo-api.sh must not pass the token as an argument");

  // Negative controls: the static check itself must be able to fail.
  const controls = [
    ["spawn", "ps" + "ql -c ok"],
    ["import", "import pg from " + "\"pg\"; new " + "Client()"],
    ["fetch", "fetch(\"/" + "intern" + "al/releases/refresh\")"],
    ["sql", "db.execute(\"del" + "ete from access.personal_tokens\")"],
    ["raw " + "sel" + "ect", "db.query(\"sel" + "ect 1\")"],
  ];
  for (const [name, sample] of controls) {
    assert.ok(violations("control", sample).length > 0, `Static check did not catch ${name}`);
  }
  assert.equal(violations("sample", "sql: \"sel" + "ect :value as v\"").length, 0,
    "Static check rejects a legitimate parameterised Data Operation definition");

  assert.deepEqual(violations("web/tests/api-demo.mjs", demo), []);
  assert.deepEqual(violations("scripts/demo-api.sh", script), []);
});

test("disabled_users_token_is_rejected_within_five_minutes", { timeout: 330_000 }, async () => {
  const preparer = state.people.preparer;
  const token = await getToken("preparer");
  const before = await bearerJson(token, "GET", apiUrl("/disclosures"));
  assert.equal(before.status(), 200, `token before disable: ${before.status()} ${redact(await before.text())}`);
  const disable = async (enabled) => {
    const keycloak = await keycloakAdminToken();
    const user = await keycloakRequest(keycloak, `/users/${encodeURIComponent(preparer.id)}`);
    await keycloakRequest(keycloak, `/users/${encodeURIComponent(preparer.id)}`, {
      method: "PUT",
      body: JSON.stringify({ ...user, enabled }),
    });
  };
  await disable(false);
  try {
    await poll(300_000, async () => {
      const response = await bearerJson(token, "GET", apiUrl("/disclosures"));
      if (response.status() === 401) return { done: true, value: response.status() };
      return { done: false, last: `HTTP ${response.status()}` };
    }, "the disabled user's token to be rejected with 401");
  } finally {
    await disable(true);
  }
});

after(async () => {
  for (const task of cleanupTasks.reverse()) {
    await Promise.resolve(task()).catch(() => {});
  }
  if (tcpServer) await new Promise((resolve) => tcpServer.close(resolve));
  process.stdout.write = originalStdoutWrite;
  process.stderr.write = originalStderrWrite;
});
