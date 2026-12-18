// Starts the dev stack for the #75 browser proof, provisions the four stand-in users in
// Keycloak (the dev realm has only the Creator, Admin and manager), and prints one line:
//   DISCLOSURE_STACK {"studioUrl":...,"runtimeUrl":...,"users":{...}}
// It stays in the foreground until stopped, then stops the hosts it started.
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../..", import.meta.url));
const gitBash = "C:\\Program Files\\Git\\bin\\bash.exe";
const bash = process.platform === "win32" && existsSync(gitBash) ? gitBash : "bash";
const script = fileURLToPath(new URL("../try-it.sh", import.meta.url));
const built = existsSync(`${root}/web/dist/runtime.html`)
  && existsSync(`${root}/src/EgxGenesis.Api/bin/Debug/net10.0/EgxGenesis.Api.dll`);
const args = [script, "--reset", "--keep", ...(built ? ["--skip-build"] : [])];

const stack = spawn(bash, args, { cwd: root, stdio: ["ignore", "pipe", "pipe"] });
let shuttingDown = false;

function shutdown(code = 0) {
  if (shuttingDown) return;
  shuttingDown = true;
  if (!stack.killed) stack.kill("SIGTERM");
  setTimeout(() => process.exit(code), 10_000).unref();
}
process.on("SIGTERM", () => shutdown(0));
process.on("SIGINT", () => shutdown(0));
stack.on("exit", (code, signal) => {
  process.exit(shuttingDown ? 0 : code ?? (signal ? 1 : 0));
});

const users = {
  preparer: { username: "disclosure.preparer", first: "Nour", last: "Preparer", password: "preparer-dev-only" },
  companyApprover: { username: "disclosure.approver", first: "Hassan", last: "Approver", password: "approver-dev-only" },
  examinerL1: { username: "disclosure.examiner1", first: "Mona", last: "Examiner", password: "examiner1-dev-only" },
  examinerL2: { username: "disclosure.examiner2", first: "Tarek", last: "Examiner", password: "examiner2-dev-only" },
};

async function ensureUsers(keycloakUrl, realm) {
  const base = keycloakUrl.replace(/\/+$/, "");
  const call = async (path, options = {}) => {
    const response = await fetch(`${base}${path}`, {
      ...options,
      headers: {
        ...(options.body && !(options.body instanceof URLSearchParams) ? { "content-type": "application/json" } : {}),
        ...options.headers,
      },
    });
    if (!response.ok) {
      throw new Error(`${options.method ?? "GET"} ${path}: ${response.status} ${await response.text()}`);
    }
    const text = await response.text();
    return text ? JSON.parse(text) : null;
  };
  const { access_token: token } = await call("/realms/master/protocol/openid-connect/token", {
    method: "POST",
    body: new URLSearchParams({
      grant_type: "password", client_id: "admin-cli",
      username: "admin", password: "admin-dev-only",
    }),
  });
  const admin = (path, options) => call(`/admin/realms/${realm}${path}`,
    { ...options, headers: { authorization: `Bearer ${token}` } });
  const result = {};
  for (const [role, spec] of Object.entries(users)) {
    let [user] = await admin(`/users?username=${encodeURIComponent(spec.username)}&exact=true`);
    if (!user) {
      await admin("/users", {
        method: "POST",
        body: JSON.stringify({
          username: spec.username,
          firstName: spec.first,
          lastName: spec.last,
          email: `${spec.username}@egx.example`,
          emailVerified: true,
          enabled: true,
          credentials: [{ type: "password", value: spec.password, temporary: false }],
        }),
      });
      [user] = await admin(`/users?username=${encodeURIComponent(spec.username)}&exact=true`);
    }
    if (!user) throw new Error(`Keycloak did not create ${spec.username}`);
    await admin(`/users/${encodeURIComponent(user.id)}/reset-password`, {
      method: "PUT",
      body: JSON.stringify({ type: "password", value: spec.password, temporary: false }),
    });
    result[role] = { username: spec.username, password: spec.password };
  }
  return result;
}

createInterface({ input: stack.stderr }).on("line", (line) => process.stderr.write(`${line}\n`));
createInterface({ input: stack.stdout }).on("line", async (line) => {
  const match = /^DISCLOSURE_STACK (.+)$/.exec(line.trim());
  if (!match) {
    process.stderr.write(`${line}\n`);
    return;
  }
  try {
    const base = JSON.parse(match[1]);
    const testUsers = await ensureUsers(base.keycloakUrl ?? "http://127.0.0.1:8080", base.realm ?? "egx-genesis");
    process.stdout.write(`DISCLOSURE_STACK ${JSON.stringify({ ...base, users: testUsers })}\n`);
  } catch (error) {
    process.stderr.write(`disclosure-stack: ${error.stack ?? error}\n`);
    shutdown(1);
  }
});
