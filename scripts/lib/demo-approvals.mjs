// Demo seed: the "Purchase approvals" Application (slug approvals) with four Application Users
// (submitter, rev1, rev2, decider), a Data Model, two Forms, role permissions and a looping
// approval Workflow. Prints SQL on stdout for scripts/demo-approvals.sh to run; Keycloak users and
// redirect URIs are converged here through the Admin API (dev realm only, like ensure-dev-directory).
//
// usage: node scripts/lib/demo-approvals.mjs   (Keycloak on 127.0.0.1:8080)
const base = (process.env.KEYCLOAK_URL ?? "http://127.0.0.1:8080").replace(/\/+$/, "");
const realm = "egx-genesis";
const slug = "approvals";
const appId = "5eed0000-0000-4000-8000-000000000201";
const amira = "5eed0000-0000-4000-8000-000000000101"; // Creator and recorded author of the Drafts
const sara = "5eed0000-0000-4000-8000-000000000102"; // platform Admin who publishes

const people = [
  { role: "submitter", username: "demo.submitter", first: "Salma", last: "Submitter", password: "submitter-dev-only" },
  { role: "rev1", username: "demo.rev1", first: "Omar", last: "Reviewer-One", password: "rev1-dev-only" },
  { role: "rev2", username: "demo.rev2", first: "Laila", last: "Reviewer-Two", password: "rev2-dev-only" },
  { role: "decider", username: "demo.decider", first: "Karim", last: "Decision-Maker", password: "decider-dev-only" },
];

async function call(path, options = {}) {
  const response = await fetch(`${base}${path}`, {
    ...options,
    headers: { ...(options.body && !(options.body instanceof URLSearchParams) ? { "content-type": "application/json" } : {}), ...options.headers },
  });
  if (!response.ok) throw new Error(`${options.method ?? "GET"} ${path} failed: ${response.status} ${await response.text()}`);
  const text = await response.text();
  return text ? JSON.parse(text) : null;
}
const { access_token: token } = await call("/realms/master/protocol/openid-connect/token", {
  method: "POST",
  body: new URLSearchParams({ grant_type: "password", client_id: "admin-cli", username: "admin", password: "admin-dev-only" }),
});
const admin = (path, options) => call(`/admin/realms/${realm}${path}`, { ...options, headers: { authorization: `Bearer ${token}` } });

for (const person of people) {
  let [user] = await admin(`/users?username=${person.username}&exact=true`);
  if (!user) {
    await admin("/users", {
      method: "POST",
      body: JSON.stringify({
        username: person.username, firstName: person.first, lastName: person.last,
        email: `${person.username}@egx.example`, emailVerified: true, enabled: true,
        credentials: [{ type: "password", value: person.password, temporary: false }],
      }),
    });
    [user] = await admin(`/users?username=${person.username}&exact=true`);
  }
  person.id = user.id;
}

// The Application's OIDC callbacks on the BFF and Elsa Studio clients (what creating an Application
// in Administration does, #218/#363), exact URIs only.
for (const [clientId, uri] of [["bff", `https://${slug}.dev.localhost:5235/signin-oidc`], ["elsa-studio", `https://${slug}.dev.localhost:5237/signin-oidc`]]) {
  const [client] = await admin(`/clients?clientId=${clientId}`);
  if (client && !client.redirectUris.includes(uri)) {
    await admin(`/clients/${client.id}`, { method: "PUT", body: JSON.stringify({ ...client, redirectUris: [...client.redirectUris, uri] }) });
  }
}

const q = (text) => `'${String(text).replaceAll("'", "''")}'`;
const json = (value) => `$j$${JSON.stringify(value)}$j$`;
const fields = ["title", "category", "amount", "justification", "quotation", "resubmitNote", "rev1Note", "rev2Note", "decisionNote"];
const entity = "Request";

const dataModel = {
  fields: [
    { name: "title", type: "string", required: true, maxLength: 120 },
    { name: "category", type: "string" },
    { name: "amount", type: "decimal", precision: 18, scale: 2 },
    { name: "justification", type: "string" },
    { name: "quotation", type: "attachment" },
    { name: "resubmitNote", type: "string" },
    { name: "rev1Note", type: "string" },
    { name: "rev2Note", type: "string" },
    { name: "decisionNote", type: "string" },
  ],
};
const text = (key, label, extra = {}) => ({ type: "textfield", key, label, ...extra });
const area = (key, label) => ({ type: "textarea", key, label });
const startForm = {
  display: "form", title: "Purchase request", name: "request", entity,
  components: [
    text("title", "Title", { validate: { required: true, maxLength: 120 } }),
    text("category", "Category (for example Equipment, Travel, Training)"),
    { type: "number", key: "amount", label: "Amount (EGP)", validate: {} },
    area("justification", "Justification"),
    { type: "attachment", key: "quotation", label: "Quotation (PDF or image)" },
  ],
};
const reviewForm = {
  display: "form", title: "Purchase review", name: "review", entity,
  components: [
    text("title", "Title", { validate: { required: true, maxLength: 120 } }),
    text("category", "Category"),
    { type: "number", key: "amount", label: "Amount (EGP)" },
    area("justification", "Justification"),
    { type: "attachment", key: "quotation", label: "Quotation" },
    area("resubmitNote", "Submitter's reply when resubmitting"),
    area("rev1Note", "Reviewer 1 note"),
    area("rev2Note", "Reviewer 2 note"),
    area("decisionNote", "Decision maker note"),
  ],
};

const perm = (action, field = "") => ({ action, entity, field });
const readAll = [perm("read"), ...fields.map((f) => perm("read", f))];
// Every role may view Forms (the Start card and task screens load them).
const viewForms = { action: "view", entity: "Form" };
const rolePermissions = {
  submitter: [viewForms, { action: "start", entity: "Workflow", field: "approval" }, perm("create"),
    ...["title", "category", "amount", "justification", "quotation", "resubmitNote"].map((f) => perm("write", f)), ...readAll],
  rev1: [viewForms, ...readAll, perm("write", "rev1Note")],
  rev2: [viewForms, ...readAll, perm("write", "rev2Note")],
  decider: [viewForms, ...readAll, perm("write", "decisionNote")],
};

// One approval Workflow with loops: every reviewer can approve, reject or send the request back.
const step = (id, name, form, outcomes, assign) => ({ id, name, form, outcomes, assign });
const steps = [
  step("rev1", "Reviewer 1 review", "review", ["Approve", "ReturnToSubmitter", "Reject"], { role: "rev1" }),
  step("rework", "Submitter rework", "review", ["Resubmit", "Withdraw"], { rule: "requester", escalation: "rev1" }),
  step("rev2", "Reviewer 2 review", "review", ["Approve", "ReturnToRev1", "ReturnToSubmitter", "Reject"],
    { role: "rev2", distinctFrom: "rev1", escalation: "decider" }),
  step("decision", "Final decision", "review", ["Approve", "ReturnToRev2", "ReturnToRev1", "ReturnToSubmitter", "Reject"],
    { role: "decider", distinctFrom: "rev1,rev2", escalation: "rev2" }),
];
const finishes = [["approved", "Approved"], ["rejected", "Rejected"], ["withdrawn", "Withdrawn"]];
const wiring = {
  rev1: { Approve: "rev2", ReturnToSubmitter: "rework", Reject: "rejected" },
  rework: { Resubmit: "rev1", Withdraw: "withdrawn" },
  rev2: { Approve: "decision", ReturnToRev1: "rev1", ReturnToSubmitter: "rework", Reject: "rejected" },
  decision: { Approve: "approved", ReturnToRev2: "rev2", ReturnToRev1: "rev1", ReturnToSubmitter: "rework", Reject: "rejected" },
};
const lit = (typeName, value) => ({ typeName, expression: { type: "Literal", value } });
const connections = Object.entries(wiring).flatMap(([from, ports]) =>
  Object.entries(ports).map(([port, to]) => ({ source: { activity: from, port }, target: { activity: to }, vertices: [] })));

const platformActivities = [
  ...steps.map((s) => ({
    id: s.id, name: s.name, type: "EgxGenesis.Modules.Workflows.HumanTaskActivity", version: 1,
    taskName: lit("String", s.name), formKey: lit("String", s.form), allowedOutcomes: lit("String[]", s.outcomes),
    ...(s.assign.role ? { assignmentRole: lit("String", s.assign.role) } : { assignmentRule: lit("String", s.assign.rule) }),
    ...(s.assign.distinctFrom ? { distinctFrom: lit("String", s.assign.distinctFrom) } : {}),
    ...(s.assign.escalation ? { escalationRole: lit("String", s.assign.escalation) } : {}),
  })),
  ...finishes.map(([id, name]) => ({ id, name, type: "Elsa.Finish", version: 1 })),
];
const platformWorkflow = { type: "Elsa.Flowchart", version: 1, name: "Purchase approval", variables: [], activities: platformActivities,
  connections: connections.map(({ source, target }) => ({ source, target })) };

const props = { canStartWorkflow: false, runAsynchronously: false };
const out = (typeName) => ({ typeName, memoryReference: {} });
const elsaActivities = [
  ...steps.map((s) => ({
    id: s.id, name: s.name, type: "EgxGenesis.Modules.Workflows.HumanTaskActivity", nodeId: null, version: 1, metadata: {},
    formKey: lit("String", s.form), outcome: out("String"), recordId: null, taskName: lit("String", s.name), assigneeId: null,
    completedAt: out("DateTimeOffset"), completedBy: out("Guid"),
    distinctFrom: s.assign.distinctFrom ? lit("String", s.assign.distinctFrom) : null,
    assignmentRole: s.assign.role ? lit("String", s.assign.role) : null,
    assignmentRule: s.assign.rule ? lit("String", s.assign.rule) : null,
    escalationRole: s.assign.escalation ? lit("String", s.assign.escalation) : null,
    allowedOutcomes: lit("String[]", JSON.stringify(s.outcomes)),
    customProperties: props,
  })),
  ...finishes.map(([id, name]) => ({ id, name, type: "Elsa.Finish", nodeId: null, version: 1, metadata: {}, customProperties: props })),
  // Every step has an inbound arrow (the send-back loops), so the flowchart must say where it starts (#526).
  { id: "start", name: "Start", type: "Elsa.Start", nodeId: null, version: 1, metadata: {}, customProperties: props },
];
const elsaConnections = [{ source: { activity: "start", port: "Done" }, target: { activity: "rev1" }, vertices: [] }, ...connections];
const elsaWorkflow = { id: "approval0flow0001", name: "Purchase approval", type: "Elsa.Flowchart", version: 1, metadata: {}, variables: [],
  activities: elsaActivities, connections: elsaConnections, customProperties: { ...props, notFoundConnections: [] } };

const definition = (kind, key, content) =>
  `INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
   VALUES (${q(appId)}, ${q(kind)}, ${q(key)}, ${json(content)}::jsonb, ${q(amira)}) ON CONFLICT (application_id, kind, key) DO UPDATE
     SET draft_content = EXCLUDED.draft_content, draft_revision = applications.definitions.draft_revision + 1
     WHERE applications.definitions.draft_content IS DISTINCT FROM EXCLUDED.draft_content;`;

// Without a Theme the Runtime shows the platform default ("Disclosure"); give the app its own name and logo.
// A solid teal 64x64 PNG, built here so no binary file is checked in.
import { deflateSync } from "node:zlib";
function solidPng(size, [r, g, b]) {
  const crcTable = Array.from({ length: 256 }, (_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
  const crc = (buf) => { let c = 0xffffffff; for (const byte of buf) c = crcTable[(c ^ byte) & 0xff] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type), data]);
    const out = Buffer.alloc(8 + data.length + 4);
    out.writeUInt32BE(data.length, 0); body.copy(out, 4); out.writeUInt32BE(crc(body), 8 + data.length);
    return out;
  };
  const header = Buffer.alloc(13); header.writeUInt32BE(size, 0); header.writeUInt32BE(size, 4); header[8] = 8; header[9] = 2;
  const row = Buffer.concat([Buffer.from([0]), Buffer.from(Array.from({ length: size }, () => [r, g, b]).flat())]);
  const raw = Buffer.concat(Array.from({ length: size }, () => row));
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", header), chunk("IDAT", deflateSync(raw)), chunk("IEND", Buffer.alloc(0))]);
}
const theme = {
  nameArabic: "طلبات الشراء", nameEnglish: "Purchase approvals",
  logo: { contentType: "image/png", base64: solidPng(64, [15, 118, 110]).toString("base64") },
  primary: "#0f766e", secondary: "#b45309", background: "#ffffff", text: "#111827",
  font: "Noto Sans Arabic", cornerRadius: "0.5rem", density: "regular", mode: "light", layoutTemplate: "sidebar",
  accent: "#b8893b", surface: "#ffffff", elevation: "soft", headerStyle: "plain",
};

const lines = [
  `INSERT INTO applications.applications (id, slug, name) VALUES (${q(appId)}, ${q(slug)}, 'Purchase approvals') ON CONFLICT (slug) DO NOTHING;`,
  `INSERT INTO access.application_roles (application_id, role_name) SELECT ${q(appId)}, r FROM unnest(ARRAY['submitter','rev1','rev2','decider']) r ON CONFLICT DO NOTHING;`,
  `INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer) VALUES (${q(appId)}, ${q(amira)}, true, false) ON CONFLICT (application_id, user_id) DO NOTHING;`,
  `INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer) VALUES (${q(appId)}, ${q(sara)}, false, false) ON CONFLICT (application_id, user_id) DO NOTHING;`,
  ...people.flatMap((p) => [
    `INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer) VALUES (${q(appId)}, ${q(p.id)}, false, false) ON CONFLICT (application_id, user_id) DO NOTHING;`,
    `INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee) VALUES (${q(appId)}, ${q(p.role)}, 'user', ${q(p.id)}) ON CONFLICT DO NOTHING;`,
  ]),
  definition("DataModel", entity, dataModel),
  definition("Form", "request", startForm),
  definition("Form", "review", reviewForm),
  definition("Workflow", "approval", platformWorkflow),
  definition("Theme", "theme", theme),
  definition("EntryPoint", "approval", { formKey: "request", workflowKey: "approval", recordEntity: entity }),
  ...Object.entries(rolePermissions).map(([role, permissions]) => definition("RolePermissions", role, { permissions })),
  `INSERT INTO "Elsa"."WorkflowDefinitions"
     ("Id","DefinitionId","Name","Description","ToolVersion","ProviderName","MaterializerName","MaterializerContext","StringData","BinaryData",
      "IsReadonly","Data","UsableAsActivity","CreatedAt","Version","IsLatest","IsPublished","IsSystem","TenantId","OriginalSource")
   SELECT 'demo-approval-v1','approval','Purchase approval','Four-person approval with send-back loops.','3.7',NULL,'Json',NULL,
     ${json(elsaWorkflow)}::jsonb, NULL, false,
     '{"options":{"autoUpdateConsumingWorkflows":false},"variables":[],"inputs":[],"outputs":[],"outcomes":[],"customProperties":{},"_type":"Elsa.Persistence.EFCore.Modules.Management.EFCoreWorkflowDefinitionStore+WorkflowDefinitionState, Elsa.Persistence.EFCore"}',
     false, now(), 1, true, false, false, ${q(appId)}, NULL
   WHERE NOT EXISTS (SELECT 1 FROM "Elsa"."WorkflowDefinitions" d WHERE d."DefinitionId" = 'approval' AND d."TenantId" = ${q(appId)});`,
];
process.stdout.write(lines.join("\n") + "\n");
