# Developer setup

Prerequisites (all free and open source, ADR-0050):

- .NET 10 SDK
- Node.js 24
- Docker Engine **inside WSL 2** — not Docker Desktop, which is paid for organisations of EGX's size

## Docker Engine inside WSL 2

Run these in your WSL 2 distro (Ubuntu shown):

```bash
# Docker's official repository
sudo apt-get update
sudo apt-get install -y ca-certificates curl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] \
  https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" | \
  sudo tee /etc/apt/sources.list.d/docker.list
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-compose-plugin

# Run docker without sudo
sudo usermod -aG docker $USER
# Requires systemd enabled in /etc/wsl.conf ([boot] systemd=true)
sudo systemctl enable --now docker
```

Open a new WSL session (or `wsl --shutdown` and reopen) so the group change applies, then check:

```bash
docker version
docker compose version
```

## Running the harness

From the repository root (in WSL, or in any terminal whose `docker` points at the WSL 2 engine):

```bash
docker compose up -d        # PostgreSQL on 5432, Keycloak admin console on http://127.0.0.1:8080 (KC_HOSTNAME default)
scripts/build.sh            # build the .NET solution and the web app
scripts/test.sh             # fast suite (PostgreSQL and Keycloak for the login tests; skips the Phase 0 spikes)
scripts/scan-secrets.sh     # scan the current branch's commits for credentials (requires a full clone)
scripts/scan-dependencies.sh # no high or critical dependency vulnerabilities
```

The RLS isolation (P6), Elsa completion (P1) and two-host cluster (P3) proofs use PostgreSQL.
Browser checks run through Playwright; `scripts/test.sh` installs Chromium after `scripts/build.sh`
installs the locked web dependencies. The tests use the throwaway Compose credentials.

The credentials in `compose.yml` are throwaway local-development defaults. Override them with a
local `.env` file (git-ignored) if you need different ones. Never put real EGX hostnames or
credentials in the repository (ADR-0039).

### Secret and dependency scans (issue #193)

`scripts/scan-secrets.sh` runs gitleaks on commits reachable from `HEAD`, including merge commits.
The security workflow runs it on all pull requests and pushes. Use a full clone and pass
`--history` to scan all available refs. On 2026-12-10, the review checkout's 87 reachable commits
across all refs scanned clean. The exceptions in `.gitleaks.toml` are limited to known demonstration
values and their expected files.

`scripts/scan-dependencies.sh` checks the .NET solution and web lockfile for known vulnerabilities,
including transitive dependencies. High or critical findings and incomplete audits fail the job.
The fast test suite covers both scanners. EGX GitLab runners can set `GITLEAKS_BIN` to the pinned
mirror binary and configure NuGet and npm sources that provide vulnerability data.

### Recovering from a stale login-test realm (issue #195)

The login and Studio tests import throwaway realms named `egx-bff-test-*` with fresh user IDs
and delete them on teardown. If a test process is killed, its realm can remain, and Keycloak can
still import `egx-genesis`. Realms left by older tests may share the development realm's fixed
user IDs. That can block the import with `duplicate key value violates unique constraint
"constraint_fb"` on `USER_ENTITY`.

When Keycloak is healthy and no login or Studio tests are running, delete any leftover
`egx-bff-test-*` realms in the local admin console. If Keycloak cannot start, reset its local
database with the commands below. This removes any custom realms, users, and clients in that
database.

```bash
docker compose stop keycloak &&
docker compose exec -T postgres sh -c '
  psql -U "$POSTGRES_USER" -d postgres -v ON_ERROR_STOP=1 \
    -c "DROP DATABASE IF EXISTS keycloak WITH (FORCE);" -c "CREATE DATABASE keycloak;"
' &&
docker compose up -d --wait keycloak
```

Keycloak re-imports `egx-genesis` on that boot.

### Logging in on an Application subdomain (issue #57)

Keycloak imports the throwaway realm `egx-genesis` on first boot (user `amira.hassan`,
password `amira-dev-only`). PostgreSQL initializes the roles and schemas on a fresh volume
through `docker/postgres/initdb-bootstrap.sh`, and `scripts/test.sh` applies
`docker/postgres/bootstrap.sql` before running the tests. Test fixtures apply the numbered
migrations in `docker/postgres/migrations/` with the same `MigrationRunner` the worker uses.
For an existing local volume, converge it the same way (no reset needed):

```bash
for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
  set -- "$@" -v "${role}_verifier=egx-$(printf '%s' "$role" | tr '_' '-')-dev-only"
done
docker compose exec -T postgres psql -U egx -d egx_genesis -v ON_ERROR_STOP=1 "$@" \
  -f - < docker/postgres/bootstrap.sql
dotnet run --project src/EgxGenesis.Worker -- migrate \
  --Migrations:Directory="$PWD/docker/postgres/migrations" \
  "--Migrations:ConnectionString=Host=127.0.0.1;Port=5432;Username=egx_deploy;Password=egx-deploy-dev-only;Database=egx_genesis" \
  "--Workflows:ConnectionString=Host=127.0.0.1;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis"
docker compose exec -T postgres psql -U egx -d egx_genesis -v ON_ERROR_STOP=1 < docker/postgres/dev-seeds.sql
```

If the realm was already imported, update the `bff` client’s redirect and post-logout
redirect URIs to match the current realm file. Keycloak skips startup import for existing
realms.

Run `dotnet dev-certs https --trust` and use the Api’s `https` launch profile. Open
`https://hr.dev.localhost:5235/` or `https://hr.dev.localhost:5235/bff/login`. The HTTPS
development certificate covers `*.dev.localhost`. After login the browser returns to the
Application subdomain and displays the user’s name, department and manager. Visiting
`https://procurement.dev.localhost:5235/` in the same browser uses the Keycloak session
without asking for credentials again.

The dev defaults live in `appsettings.Development.json` and the local realm JSON.
For a deployment, configure the HTTPS Keycloak authority and confidential client via
`Auth__Authority`, `Auth__ClientId` and `Auth__ClientSecret`. Supply the platform domain
and Access runtime connection through `Platform__Domain` and `Access__ConnectionString`.
Use the deployment’s secret provider for credentials. Apply the session migration with
the migration role before starting the BFF.

For multiple BFF hosts, configure the same protected key ring through
`Auth__KeyRingDirectory`, `Auth__KeyRingCertificatePath` and, if required by the PFX,
`Auth__KeyRingCertificatePassword`. Mount the shared directory and encryption certificate
on each host. The edge must preserve the HTTPS scheme and Application host seen by the BFF.

See [ADR-0016](adr/0016-people-facts-from-directory-roles-per-application.md#keycloak-federation-settings)
for the EGX Active Directory configuration and freshness checks.

### Running the Human Task integration tests

Each two-host test creates and drops its own database. To run the Human Task restart and
reconciliation tests on their own:

```bash
docker compose up -d --wait postgres
dotnet test src/EgxGenesis.slnx --filter FullyQualifiedName~HumanTaskRestartTests
```

### Opening Elsa Studio locally (issue #65)

Elsa Studio is a separate Development/Test host; the production Compose configuration does not
serve it. The throwaway realm includes its OIDC client; `scripts/try-it.sh` seeds `amira.hassan`
Creator Membership in `hr` for the checkpoint walkthroughs. In this Elsa-only flow, grant it through
the Admin API (`PUT /api/admin/applications/hr/memberships/{userId}`, issue #174) before working in
the Studio.

```bash
docker compose up -d --wait postgres keycloak

# Bootstrap and apply the versioned migrations, then seed the dev Applications when reusing an existing volume.
for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
  set -- "$@" -v "${role}_verifier=egx-$(printf '%s' "$role" | tr '_' '-')-dev-only"
done
docker compose exec -T postgres psql -U egx -d egx_genesis -v ON_ERROR_STOP=1 "$@" \
  -f - < docker/postgres/bootstrap.sql
dotnet run --project src/EgxGenesis.Worker -- migrate \
  --Migrations:Directory="$PWD/docker/postgres/migrations" \
  "--Migrations:ConnectionString=Host=127.0.0.1;Port=5432;Username=egx_deploy;Password=egx-deploy-dev-only;Database=egx_genesis" \
  "--Workflows:ConnectionString=Host=127.0.0.1;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis"
docker compose exec -T postgres psql -U egx -d egx_genesis -v ON_ERROR_STOP=1 < docker/postgres/dev-seeds.sql

dotnet dev-certs https --trust
dotnet run --project src/EgxGenesis.StudioHost --launch-profile https
```

Open **https://hr.dev.localhost:5237/workflows/definitions** and log in as **amira.hassan** with
**amira-dev-only**. Create a Workflow, add an Activity and save: it remains a Draft in the `hr`
Application's Elsa tenant. Creator, Reviewer and Admin direct Publish/execute calls are refused.

Publish remains on the existing Release path. To exercise it, also run
`dotnet run --project src/EgxGenesis.Api --launch-profile https` and configure its Development
`Platform:StudioUrl` (already `https://127.0.0.1:5237`) to reach the Studio host. A Reviewer or Admin
can then POST `/api/design/applications/hr/publish` through the authenticated, CSRF-protected BFF;
the Release manifest pins the Workflow Definition ids and Versions.

Keycloak imports the realm only when it does not already exist. If an older local realm is still
present, delete the throwaway `egx-genesis` realm in the admin console at
`http://127.0.0.1:8080` (`admin` / `admin-dev-only`) and restart Keycloak with
`docker compose restart keycloak`; then reapply the database seed above. This replaces only local
throwaway accounts and clients.

### Attachment scanning

The Attachment pipeline (#79, ADR-0028) is product code now. The fast suite replaces SeaweedFS
and ClamAV with an in-memory store and a scripted scanner, so it needs neither container:

```bash
dotnet test src/EgxGenesis.Api.Tests --filter "FullyQualifiedName~AttachmentTests"
```

To exercise the real scanner or storage manually, start the digest-pinned containers:

```bash
docker compose up -d --wait seaweedfs clamav
```

The first ClamAV start downloads signatures (a minute or two).

### Running the two-host worker tests

These tests start two independent platform worker processes against a fresh PostgreSQL
database with Elsa and Quartz migrated before either worker starts. The timer scenario runs with both workers live and with the scheduling worker
killed before the timer is due. The restart scenario stops both processes before starting
two new ones. Run it with:

```bash
docker compose up -d --wait postgres
dotnet test src/EgxGenesis.slnx --filter FullyQualifiedName~TwoHostElsaClusterTests
```
