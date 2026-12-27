// Checks for scripts/try-it.sh (#270): the egx_app Publish connection on egx_genesis_try
// and the idempotent dev-realm provisioning of the egx-directory client and manager user.
import assert from "node:assert/strict";
import { execFile, execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import http from "node:http";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

const execFileAsync = promisify(execFile);

const scriptPath = fileURLToPath(new URL("../try-it.sh", import.meta.url));
const helperPath = fileURLToPath(new URL("../lib/ensure-dev-directory.mjs", import.meta.url));
const realmPath = fileURLToPath(new URL("../../docker/keycloak/egx-genesis-realm.json", import.meta.url));
const clientSecret = "egx-directory-dev-only";

test("try-it exports the egx_app Publish connection on egx_genesis_try and directory settings", () => {
  const script = readFileSync(scriptPath, "utf8");
  const exportLines = script.split("\n").map((line) => line.trim()).filter((line) => line.startsWith("export "));
  const env = JSON.parse(execFileSync("bash", [
    "-c",
    `set -euo pipefail; db=egx_genesis_try; module=Test; low=test\n${exportLines.join("\n")}\nnode -e "console.log(JSON.stringify(process.env))"`,
  ], { encoding: "utf8" }));

  assert.equal(env.Applications__AppConnectionString,
    "Host=127.0.0.1;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=egx_genesis_try");
  assert.equal(env.Test__ConnectionString,
    "Host=127.0.0.1;Port=5432;Username=egx_test;Password=egx-test-dev-only;Database=egx_genesis_try");
  assert.match(env.Applications__AppConnectionString, /Database=egx_genesis_try$/);
  assert.equal(env.Directory__KeycloakAdminUrl, "http://127.0.0.1:8080");
  assert.equal(env.Directory__Realm, "egx-genesis");
  assert.match(script, new RegExp(`^directory_secret=${clientSecret}$`, "m"));
  assert.match(script, /exec env "Secrets__directory-client-secret=\$directory_secret" dotnet/);
});

test("try-it points every Api database connection at egx_genesis_try", () => {
  const script = readFileSync(scriptPath, "utf8");
  const exportLines = script.split("\n").map((line) => line.trim()).filter((line) => line.startsWith("export "));
  const env = JSON.parse(execFileSync("bash", [
    "-c",
    `set -euo pipefail; db=egx_genesis_try; module=Test; low=test\n${exportLines.join("\n")}\nnode -e "console.log(JSON.stringify(process.env))"`,
  ], { encoding: "utf8" }));
  // The per-module loop exports <Module>__ConnectionString for each name it lists.
  const looped = script.match(/^for module in (.+); do$/m)[1].split(" ");
  const settings = JSON.parse(readFileSync(
    fileURLToPath(new URL("../../src/EgxGenesis.Api/appsettings.Development.json", import.meta.url)), "utf8"));
  const keys = [];
  const walk = (node, path) => {
    for (const [key, value] of Object.entries(node)) {
      const name = path ? `${path}__${key}` : key;
      if (value && typeof value === "object") walk(value, name);
      else if (typeof value === "string" && value.includes("Database=egx_genesis")) keys.push(name);
    }
  };
  walk(settings, "");
  assert.ok(keys.length > 0);
  for (const key of keys.filter((k) => !looped.some((m) => k === `${m}__ConnectionString`)))
    assert.match(env[key] ?? "", /Database=egx_genesis_try$/, `${key} still uses the test database`);
});

test("dev realm import defines the directory client and Amira's manager", () => {
  const realm = JSON.parse(readFileSync(realmPath, "utf8"));
  const directory = realm.clients.find((client) => client.clientId === "egx-directory");
  assert.ok(directory, "egx-genesis-realm.json is missing the egx-directory client");
  assert.equal(directory.publicClient, false);
  assert.equal(directory.serviceAccountsEnabled, true);
  assert.equal(directory.standardFlowEnabled, false);
  assert.equal(directory.directAccessGrantsEnabled, false);
  assert.equal(directory.secret, clientSecret);
  assert.notEqual(directory.fullScopeAllowed, false);
  assert.ok(directory.defaultClientScopes.includes("kc-admin-api"));
  const platformInternal = realm.clients.find((client) => client.clientId === "platform-internal");
  assert.ok(platformInternal, "egx-genesis-realm.json is missing the platform-internal client");
  assert.equal(platformInternal.serviceAccountsEnabled, true);
  assert.equal(platformInternal.standardFlowEnabled, false);
  assert.ok(platformInternal.defaultClientScopes.includes("egx-api"));
  const apiScope = realm.clientScopes.find((scope) => scope.name === "egx-api");
  assert.ok(apiScope, "egx-genesis-realm.json is missing the egx-api client scope");
  assert.equal(apiScope.protocolMappers.find((mapper) => mapper.name === "audience-egx-api")
    ?.config["included.custom.audience"], "egx-api");

  const amira = realm.users.find((user) => user.username === "amira.hassan");
  const manager = realm.users.find((user) => user.username === "ahmed.mahmoud");
  assert.ok(manager, "egx-genesis-realm.json is missing Amira's manager");
  assert.equal(`${manager.firstName} ${manager.lastName}`, "Ahmed Mahmoud");
  assert.ok(amira.attributes.manager[0].startsWith(`CN=${manager.firstName} ${manager.lastName},`));
});

test("service clients get only their realm-management roles and provisioning is idempotent", async () => {
  const state = {
    clients: [
      { id: "realm-mgmt-uuid", clientId: "realm-management" },
      { id: "bff-uuid", clientId: "bff", protocolMappers: [{ name: "groups", protocolMapper: "oidc-group-membership-mapper" }] },
    ],
    otpStep: { id: "otp-step", providerId: "auth-otp-form" },
    otpConfigs: [],
    serviceAccountRoles: {},
    realmRoles: { "sa-egx-directory": [{ id: "default-role", name: "default-roles-egx-genesis" }] },
    defaultScopes: {},
    users: [],
    posts: 0,
    amira: { id: "amira-uuid", username: "amira.hassan", attributes: { department: ["Disclosure Operations"] } },
    profile: { attributes: [{ name: "username" }, { name: "email" }] },
    profilePuts: 0,
    userPuts: 0,
  };
  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url, "http://127.0.0.1");
    if (url.pathname === "/realms/master/protocol/openid-connect/token") {
      await readBody(req);
      res.setHeader("content-type", "application/json");
      res.end(JSON.stringify({ access_token: "admin-token" }));
      return;
    }
    const body = await readBody(req);
    res.setHeader("content-type", "application/json");
    if (url.pathname === "/admin/realms/egx-genesis/clients" && req.method === "GET") {
      const found = state.clients.filter((client) => client.clientId === url.searchParams.get("clientId"));
      res.end(JSON.stringify(found));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/clients" && req.method === "POST") {
      state.posts += 1;
      state.clients.push({ id: `${body.clientId}-uuid`, ...body });
      res.statusCode = 201;
      res.end("{}");
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis") {
      res.end(JSON.stringify({ browserFlow: "browser" }));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/authentication/flows/browser/executions") {
      res.end(JSON.stringify([{ id: "cookie-step", providerId: "auth-cookie" }, state.otpStep]));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/authentication/executions/otp-step/config" && req.method === "POST") {
      state.otpConfigs.push(body);
      state.otpStep.authenticationConfig = "otp-config";
      res.statusCode = 201;
      res.end("{}");
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/clients/bff-uuid/protocol-mappers/models" && req.method === "POST") {
      state.clients.find((client) => client.clientId === "bff").protocolMappers.push(body);
      res.statusCode = 201;
      res.end("{}");
      return;
    }
    const clientPath = url.pathname.match(/^\/admin\/realms\/egx-genesis\/clients\/([^/]+)-uuid(\/.*)?$/);
    if (clientPath && clientPath[1] !== "realm-mgmt") {
      const [, clientId, rest = ""] = clientPath;
      if (rest === "" && req.method === "PUT") {
        const index = state.clients.findIndex((client) => client.clientId === clientId);
        state.clients[index] = { ...state.clients[index], ...body };
        res.statusCode = 204;
        res.end("{}");
        return;
      }
      if (rest === "/service-account-user") {
        res.end(JSON.stringify({ id: `sa-${clientId}`, username: `service-account-${clientId}` }));
        return;
      }
      const scopes = (state.defaultScopes[clientId] ??= ["profile"]);
      if (rest === "/default-client-scopes") {
        res.end(JSON.stringify(scopes.map((name) => ({ id: `${name}-id`, name }))));
        return;
      }
      if (rest === "/default-client-scopes/kc-admin-api-id" && req.method === "PUT") {
        scopes.push("kc-admin-api");
        res.statusCode = 200;
        res.end("");
        return;
      }
    }
    const roleName = url.pathname.match(/^\/admin\/realms\/egx-genesis\/clients\/realm-mgmt-uuid\/roles\/(.+)$/);
    if (roleName) {
      res.end(JSON.stringify({ id: `${roleName[1]}-id`, name: roleName[1] }));
      return;
    }
    const userPath = url.pathname.match(/^\/admin\/realms\/egx-genesis\/users\/(sa-[^/]+)\/role-mappings\/(clients\/realm-mgmt-uuid|realm)$/);
    if (userPath) {
      const [, user, kind] = userPath;
      if (kind === "realm") {
        if (req.method === "DELETE") state.realmRoles[user] = [];
        res.end(JSON.stringify(state.realmRoles[user] ?? []));
        return;
      }
      const roles = (state.serviceAccountRoles[user] ??= []);
      if (req.method === "POST") {
        roles.push(...body.map((role) => role.name));
        res.statusCode = 204;
      }
      res.end(JSON.stringify(roles.map((name) => ({ id: `${name}-id`, name }))));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/client-scopes") {
      if (req.method === "POST") {
        state.scopes = [...(state.scopes ?? []), { id: "egx-api-id", ...body }];
        res.statusCode = 201;
        res.end("{}");
        return;
      }
      res.end(JSON.stringify([
        { id: "kc-admin-api-id", name: "kc-admin-api" },
        ...(state.scopes ?? []),
      ]));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/client-scopes/egx-api-id" && req.method === "PUT") {
      const index = (state.scopes ?? []).findIndex((scope) => scope.name === "egx-api");
      state.scopes[index] = { ...state.scopes[index], ...body, id: "egx-api-id" };
      res.statusCode = 204;
      res.end("{}");
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users" && url.searchParams.get("username") === "ahmed.mahmoud") {
      res.end(JSON.stringify(state.users));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users/profile" && req.method === "GET") {
      res.end(JSON.stringify(state.profile));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users/profile" && req.method === "PUT") {
      state.profilePuts += 1;
      state.profile = body;
      res.statusCode = 200;
      res.end(JSON.stringify(state.profile));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users" && url.searchParams.get("username") === "sara.adel") {
      res.end("[]"); // the department convergence skips a seeded user the realm does not hold yet
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users" && url.searchParams.get("username") === "amira.hassan") {
      res.end(JSON.stringify([state.amira]));
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users/amira-uuid" && req.method === "PUT") {
      state.userPuts += 1;
      state.amira = { ...state.amira, ...body };
      res.statusCode = 204;
      res.end("{}");
      return;
    }
    if (url.pathname === "/admin/realms/egx-genesis/users" && req.method === "POST") {
      state.users.push({ id: "manager-uuid", ...body });
      res.statusCode = 201;
      res.end("{}");
      return;
    }
    res.statusCode = 500;
    res.end(JSON.stringify({ error: `unexpected ${req.method} ${url.pathname}` }));
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const port = server.address().port;
  try {
    const env = {
      ...process.env,
      KEYCLOAK_URL: `http://127.0.0.1:${port}`,
      KEYCLOAK_REALM: "egx-genesis",
      KEYCLOAK_ADMIN_USER: "admin",
      KEYCLOAK_ADMIN_PASSWORD: "admin-dev-only",
      DIRECTORY_CLIENT_SECRET: clientSecret,
    };
    const run = async () => (await execFileAsync(process.execPath, [helperPath], { env })).stdout.trim();

    const firstManager = await run();
    const secondManager = await run();

    assert.equal(firstManager, "manager-uuid");
    assert.equal(secondManager, "manager-uuid");
    const directory = state.clients.find((client) => client.clientId === "egx-directory");
    const keycloakAdmin = state.clients.find((client) => client.clientId === "egx-keycloak-admin");
    const manageUsers = state.clients.find((client) => client.clientId === "egx-manage-users");
    const platformInternal = state.clients.find((client) => client.clientId === "platform-internal");
    assert.equal(state.clients.length, 7);
    // #476: a completed OTP step reaches the ID token, added once to an already-imported realm.
    const bff = state.clients.find((client) => client.clientId === "bff");
    assert.deepEqual(bff.protocolMappers.map((mapper) => mapper.protocolMapper),
      ["oidc-group-membership-mapper", "oidc-amr-mapper"]);
    assert.deepEqual(state.otpConfigs.map((config) => config.config["default.reference.value"]), ["otp"]);
    assert.deepEqual(state.serviceAccountRoles["sa-egx-user-status"], ["view-users", "view-realm", "view-events"]);
    assert.equal(directory.publicClient, false);
    assert.equal(directory.serviceAccountsEnabled, true);
    assert.equal(directory.standardFlowEnabled, false);
    assert.equal(directory.directAccessGrantsEnabled, false);
    assert.equal(keycloakAdmin.secret, "egx-keycloak-admin-dev-only");
    assert.equal(keycloakAdmin.serviceAccountsEnabled, true);
    assert.equal(manageUsers.secret, "egx-manage-users-dev-only");
    assert.equal(manageUsers.serviceAccountsEnabled, true);
    assert.equal(platformInternal.secret, "platform-internal-dev-only");
    assert.equal(platformInternal.serviceAccountsEnabled, true);
    assert.equal(platformInternal.protocolMappers[0].config["included.custom.audience"], "egx-api");
    assert.deepEqual(state.serviceAccountRoles["sa-egx-directory"], ["view-users"]);
    // #218: redirect URIs only. #242: Partner users and their sessions, on their own client.
    assert.deepEqual(state.serviceAccountRoles["sa-egx-keycloak-admin"], ["view-clients", "manage-clients"]);
    assert.deepEqual(state.serviceAccountRoles["sa-egx-manage-users"], ["view-users", "manage-users"]);
    assert.deepEqual(state.realmRoles["sa-egx-directory"], []);
    assert.ok(state.defaultScopes["egx-directory"].includes("kc-admin-api"));
    assert.ok(state.defaultScopes["egx-keycloak-admin"].includes("kc-admin-api"));
    assert.ok(state.defaultScopes["egx-manage-users"].includes("kc-admin-api"));
    assert.equal(state.users.length, 1);
    assert.equal(state.users[0].firstName, "Ahmed");
    assert.equal(state.users[0].lastName, "Mahmoud");
    assert.equal(state.posts, 5);
    assert.deepEqual(state.amira.attributes.manager,
      ["CN=Ahmed Mahmoud,OU=Disclosure,DC=egx,DC=local"]);
    assert.ok(state.profile.attributes.some((attribute) => attribute.name === "manager"));
    assert.ok(state.profile.attributes.some((attribute) => attribute.name === "department"));
    const partnerId = state.profile.attributes.filter((attribute) => attribute.name === "partner_id");
    assert.equal(partnerId.length, 1, "partner_id must be declared exactly once across two runs");
    assert.deepEqual(partnerId[0].permissions, { view: ["admin"], edit: ["admin"] });
    assert.equal(state.profile.unmanagedAttributePolicy, undefined,
      "do not set unmanagedAttributePolicy; declare partner_id with admin-only permissions");
    assert.equal(state.profilePuts, 3); // manager, department and partner_id, each declared once
    assert.equal(state.userPuts, 1);
  } finally {
    server.closeAllConnections();
    await new Promise((resolve) => server.close(resolve));
  }
});

async function readBody(req) {
  let raw = "";
  for await (const chunk of req) raw += chunk;
  return raw && req.headers["content-type"]?.includes("application/json") ? JSON.parse(raw) : {};
}
