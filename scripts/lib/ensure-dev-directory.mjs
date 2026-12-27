// Converges the throwaway dev realm's egx-directory, egx-keycloak-admin and egx-manage-users
// service accounts (ADR-0016, #166, #218, #242) and
// Amira's manager on an already-imported realm, where Keycloak skips the startup import.
// Prints the manager's Keycloak user id so try-it.sh can grant his Application Membership.
//
// usage: node scripts/lib/ensure-dev-directory.mjs
import { readFileSync } from "node:fs"

const base = (process.env.KEYCLOAK_URL ?? "http://127.0.0.1:8080").replace(/\/+$/, "");
const realm = process.env.KEYCLOAK_REALM ?? "egx-genesis";
const adminUser = process.env.KEYCLOAK_ADMIN_USER ?? "admin";
const adminPassword = process.env.KEYCLOAK_ADMIN_PASSWORD ?? "admin-dev-only";
const clientSecret = process.env.DIRECTORY_CLIENT_SECRET ?? "egx-directory-dev-only";

async function call(path, options = {}) {
  const response = await fetch(`${base}${path}`, {
    ...options,
    headers: {
      ...(options.body ? { "content-type": "application/json" } : {}),
      ...options.headers,
    },
  });
  if (!response.ok) {
    throw new Error(`${options.method ?? "GET"} ${path} failed: ${response.status} ${await response.text()}`);
  }
  const text = await response.text();
  return text ? JSON.parse(text) : null;
}

const { access_token: token } = await call("/realms/master/protocol/openid-connect/token", {
  method: "POST",
  body: new URLSearchParams({
    grant_type: "password",
    client_id: "admin-cli",
    username: adminUser,
    password: adminPassword,
  }).toString(),
  headers: { "content-type": "application/x-www-form-urlencoded" },
});
const admin = (path, options) => call(`/admin/realms/${realm}${path}`, {
  ...options,
  headers: { authorization: `Bearer ${token}` },
});

// A service-account client with only the realm-management roles it needs; an already-imported
// realm skips the startup import, so each client is converged here from its spec.
async function ensureServiceClient(clientId, secret, roleNames) {
  const spec = {
    clientId,
    secret,
    publicClient: false,
    serviceAccountsEnabled: true,
    standardFlowEnabled: false,
    implicitFlowEnabled: false,
    directAccessGrantsEnabled: false,
    protocol: "openid-connect",
  };
  let [client] = await admin(`/clients?clientId=${clientId}`);
  if (!client) {
    await admin("/clients", { method: "POST", body: JSON.stringify(spec) });
    [client] = await admin(`/clients?clientId=${clientId}`);
  } else {
    await admin(`/clients/${client.id}`, { method: "PUT", body: JSON.stringify({ ...client, ...spec }) });
  }

  const serviceAccount = await admin(`/clients/${client.id}/service-account-user`);
  const [realmManagement] = await admin("/clients?clientId=realm-management");
  const mappings = `/users/${serviceAccount.id}/role-mappings/clients/${realmManagement.id}`;
  const granted = await admin(mappings);
  const missing = [];
  for (const name of roleNames) {
    const role = await admin(`/clients/${realmManagement.id}/roles/${name}`);
    if (!granted.some((existing) => existing.id === role.id)) missing.push(role);
  }
  if (missing.length > 0) await admin(mappings, { method: "POST", body: JSON.stringify(missing) });

  // Keycloak 26.8.2's Admin API audience check requires the kc-admin-api client scope (ADR-0016).
  const scopes = await admin("/client-scopes");
  const adminScope = scopes.find((scope) => scope.name === "kc-admin-api");
  const assignedScopes = await admin(`/clients/${client.id}/default-client-scopes`);
  if (!assignedScopes.some((scope) => scope.id === adminScope.id)) {
    await admin(`/clients/${client.id}/default-client-scopes/${adminScope.id}`, { method: "PUT" });
  }

  const realmRoles = await admin(`/users/${serviceAccount.id}/role-mappings/realm`);
  if (realmRoles.length > 0) {
    await admin(`/users/${serviceAccount.id}/role-mappings/realm`, {
      method: "DELETE",
      body: JSON.stringify(realmRoles),
    });
  }
}

const realmFile = JSON.parse(readFileSync(
  new URL("../../docker/keycloak/egx-genesis-realm.json", import.meta.url), "utf8"))
await ensureServiceClient("egx-directory", clientSecret, ["view-users"]);
// #218: the Admin area registers each Application's redirect URI through this client.
const keycloakAdmin = realmFile.clients.find((client) => client.clientId === "egx-keycloak-admin");
await ensureServiceClient(keycloakAdmin.clientId, keycloakAdmin.secret,
  realmFile.users.find((user) => user.serviceAccountClientId === keycloakAdmin.clientId)
    .clientRoles["realm-management"]);
// #242: Partner users and their sessions get their own client, never the redirect client.
const manageUsers = realmFile.clients.find((client) => client.clientId === "egx-manage-users");
await ensureServiceClient(manageUsers.clientId, manageUsers.secret,
  realmFile.users.find((user) => user.serviceAccountClientId === manageUsers.clientId)
    .clientRoles["realm-management"]);

// #245: Personal API Tokens check the user's enabled state and roles through this read-only client.
const userStatus = realmFile.clients.find((client) => client.clientId === "egx-user-status");
await ensureServiceClient(userStatus.clientId, userStatus.secret,
  realmFile.users.find((user) => user.serviceAccountClientId === userStatus.clientId)
    .clientRoles["realm-management"]);

// #89: the platform-internal Service Identity client, with the Runtime audience mapper.
// An already-imported realm skips startup import, so converge it here too.
async function ensureAudienceClient(clientId, secret, audience) {
  const mapper = {
    name: "audience-egx-api",
    protocol: "openid-connect",
    protocolMapper: "oidc-audience-mapper",
    consentRequired: false,
    config: { "included.custom.audience": audience, "access.token.claim": "true" },
  };
  const spec = {
    clientId,
    secret,
    publicClient: false,
    serviceAccountsEnabled: true,
    standardFlowEnabled: false,
    implicitFlowEnabled: false,
    directAccessGrantsEnabled: false,
    protocol: "openid-connect",
    fullScopeAllowed: false,
    protocolMappers: [mapper],
  };
  const [client] = await admin(`/clients?clientId=${clientId}`);
  if (!client) {
    await admin("/clients", { method: "POST", body: JSON.stringify(spec) });
    return;
  }
  const protocolMappers = [
    ...(client.protocolMappers ?? []).filter((existing) => existing.name !== mapper.name),
    mapper,
  ];
  await admin(`/clients/${client.id}`, {
    method: "PUT",
    body: JSON.stringify({ ...client, ...spec, protocolMappers }),
  });
}

// #476: an already-imported realm lacks the OTP step's authenticator reference and the BFF's
// amr mapper, so an OTP login would not count as MFA. Converge both from the checked-in realm.
const amrMapper = realmFile.clients.find((client) => client.clientId === "bff")
  .protocolMappers.find((mapper) => mapper.protocolMapper === "oidc-amr-mapper");
const [bff] = await admin("/clients?clientId=bff");
if (!bff.protocolMappers?.some((mapper) => mapper.protocolMapper === amrMapper.protocolMapper)) {
  await admin(`/clients/${bff.id}/protocol-mappers/models`, { method: "POST", body: JSON.stringify(amrMapper) });
}
const otpReference = realmFile.authenticatorConfig.find((config) => config.alias === "partner-otp");
// A realm imported before the Partner flow (#76) still logs in with another flow; use the live one.
const { browserFlow } = await admin("");
const otpStep = (await admin(`/authentication/flows/${encodeURIComponent(browserFlow)}/executions`))
  .find((execution) => execution.providerId === "auth-otp-form");
if (otpStep && !otpStep.authenticationConfig) {
  await admin(`/authentication/executions/${otpStep.id}/config`, { method: "POST", body: JSON.stringify(otpReference) });
}

const platformInternalSpec = realmFile.clients.find((client) => client.clientId === "platform-internal");
await ensureAudienceClient(platformInternalSpec.clientId,
  process.env.PLATFORM_INTERNAL_CLIENT_SECRET ?? platformInternalSpec.secret,
  process.env.PLATFORM_RUNTIME_AUDIENCE ?? "egx-api");

// The realm-level audience client scope Admin API-created Service Identities are assigned.
const apiScopeSpec = realmFile.clientScopes.find((scope) => scope.name === "egx-api");
const scopes = await admin("/client-scopes");
const existingScope = scopes.find((scope) => scope.name === apiScopeSpec.name);
if (!existingScope) {
  await admin("/client-scopes", {
    method: "POST",
    body: JSON.stringify({
      name: apiScopeSpec.name,
      description: apiScopeSpec.description,
      protocol: apiScopeSpec.protocol,
      attributes: apiScopeSpec.attributes,
      protocolMappers: apiScopeSpec.protocolMappers,
    }),
  });
} else {
  await admin(`/client-scopes/${existingScope.id}`, {
    method: "PUT",
    body: JSON.stringify({ ...existingScope, ...apiScopeSpec, id: existingScope.id }),
  });
}

const managerSpec = {
  username: "ahmed.mahmoud",
  firstName: "Ahmed",
  lastName: "Mahmoud",
  email: "ahmed.mahmoud@egx.example",
  emailVerified: true,
  enabled: true,
  credentials: [{ type: "password", value: "ahmed-dev-only", temporary: false }],
};
let [manager] = await admin("/users?username=ahmed.mahmoud&exact=true");
if (!manager) {
  await admin("/users", { method: "POST", body: JSON.stringify(managerSpec) });
  [manager] = await admin("/users?username=ahmed.mahmoud&exact=true");
}

// An already-imported realm keeps Amira's users array from before the manager claim existed,
// so #166's "requester's manager" would never resolve. Converge the attribute from the
// checked-in realm, the same source the first boot imports.
const managerDn = realmFile.users.find((user) => user.username === "amira.hassan")?.attributes
  ?.manager?.[0]
if (managerDn) {
  // Keycloak 26's declarative user profile drops an attribute it does not declare, so an
  // already-imported realm never stored the claim the token mapper and #166 read.
  const profile = await admin("/users/profile")
  if (!profile.attributes.some((attribute) => attribute.name === "manager")) {
    profile.attributes.push({
      name: "manager",
      displayName: "manager",
      multivalued: true,
      permissions: { view: ["admin", "user"], edit: ["admin", "user"] },
    })
    await admin("/users/profile", { method: "PUT", body: JSON.stringify(profile) })
  }
  const [amira] = await admin("/users?username=amira.hassan&exact=true")
  if (amira) {
    const current = amira.attributes?.manager ?? []
    if (current.length !== 1 || current[0] !== managerDn) {
      await admin(`/users/${amira.id}`, {
        method: "PUT",
        body: JSON.stringify({ ...amira, attributes: { ...amira.attributes, manager: [managerDn] } }),
      })
    }
  }
}
// Same drop for "department": the Admin screens show it next to a person's name, so declare it
// and converge it for every seeded user that carries one.
{
  const profile = await admin("/users/profile")
  if (!profile.attributes.some((attribute) => attribute.name === "department")) {
    profile.attributes.push({
      name: "department",
      displayName: "department",
      multivalued: true,
      permissions: { view: ["admin", "user"], edit: ["admin"] },
    })
    await admin("/users/profile", { method: "PUT", body: JSON.stringify(profile) })
  }
  for (const seeded of realmFile.users) {
    const department = seeded.attributes?.department?.[0]
    if (!department) continue
    const [user] = await admin(`/users?username=${encodeURIComponent(seeded.username)}&exact=true`)
    if (user && user.attributes?.department?.[0] !== department) {
      await admin(`/users/${user.id}`, {
        method: "PUT",
        body: JSON.stringify({ ...user, attributes: { ...user.attributes, department: [department] } }),
      })
    }
  }
}
// #480: the realm files do not declare partner_id in the user profile yet, so Keycloak 26
// drops it and the conditional OTP flow never sees the Partner user. Admin-only so a Partner
// cannot clear their own MFA requirement; remove this when the realm files declare it.
{
  const profile = await admin("/users/profile")
  if (!profile.attributes.some((attribute) => attribute.name === "partner_id")) {
    profile.attributes.push({
      name: "partner_id",
      displayName: "partner_id",
      multivalued: true,
      permissions: { view: ["admin"], edit: ["admin"] },
    })
    await admin("/users/profile", { method: "PUT", body: JSON.stringify(profile) })
  }
}
console.log(manager.id)
