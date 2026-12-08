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
docker compose up -d        # PostgreSQL on 5432, Keycloak admin console on http://localhost:8080
scripts/build.sh            # build the .NET solution and the web app
scripts/test.sh             # fast suite (PostgreSQL only; skips the Phase 0 spikes)
scripts/test.sh             # fast suite (PostgreSQL and Keycloak for the login tests; skips the Phase 0 spikes)
```

The RLS isolation (P6), Elsa completion (P1), Elsa Studio Draft-only (P2) and two-host
cluster (P3) spikes use PostgreSQL. P2 also provisions a temporary Keycloak realm and runs headless Chromium through
Playwright. The browser is installed by `scripts/test.sh --all` after `scripts/build.sh` installs the
locked web dependencies. The tests use the throwaway Compose credentials.

The credentials in `compose.yml` are throwaway local-development defaults. Override them with a
local `.env` file (git-ignored) if you need different ones. Never put real EGX hostnames or
credentials in the repository (ADR-0039).

### Logging in on an Application subdomain (issue #57)

Keycloak imports the throwaway realm `egx-genesis` (user `amira.hassan` / `amira-dev-only`) on
first boot. Run the Api with the `https` profile and open
`https://hr.localhost:5235/bff/login`: after Keycloak's login form you land back on the
subdomain, and `https://hr.localhost:5235/bff/user` shows the directory facts (name, department,
manager) with the Application slug from the host. `*.localhost` resolves to your machine, and
the session cookie is `__Host-`-prefixed, hence the https profile. A second Application subdomain
(e.g. `procurement.localhost:5235`) logs in silently: Keycloak's SSO session spans the subdomains
while each keeps its own host-only cookie (ADR-0020, ADR-0025).

The dev realm, client secret and database credentials in `appsettings.json` and
`docker/keycloak/egx-genesis-realm.json` are throwaway local-development values; production
overrides them with environment variables (ADR-0039).

### Running the Elsa completion spike

Each P1 test creates and drops its own database. To run P1 on its own:

```bash
docker compose up -d --wait postgres
dotnet test src/EgxGenesis.slnx --filter FullyQualifiedName~ElsaCompletionTests
```

### Running the Elsa Studio draft-only spike

The P2 fixture provisions one throwaway Keycloak realm, two Elsa API hosts (development and
production-like) and the real Elsa Studio host, then removes them all. On Linux install the
Chromium system libraries once with `npm exec --prefix web --no -- playwright install-deps chromium`
after `npm ci --prefix web`. Run the spike with:

```bash
npm ci --prefix web
npm exec --prefix web --no -- playwright install --only-shell chromium
docker compose up -d --wait postgres keycloak
dotnet test src/EgxGenesis.slnx --filter FullyQualifiedName~StudioDraftOnlyTests
```

### Running the attachment scan spike

P10 uploads to a minimal API that type-checks content, quarantines, scans with the ClamAV
container and gates downloads on the verdict. The first ClamAV start downloads signatures
(a minute or two). Run it with:

```bash
docker compose up -d --wait clamav
dotnet test src/EgxGenesis.slnx --filter "FullyQualifiedName~AttachmentScan|FullyQualifiedName~ScanOutage"
```

### Running the two-host cluster spike

Each P3 test starts two independent Elsa worker processes against a fresh PostgreSQL
database. The timer scenario runs with both workers live and with the scheduling worker
killed before the timer is due. The restart scenario stops both processes before starting
two new ones. Run it with:

```bash
docker compose up -d --wait postgres
dotnet test src/EgxGenesis.slnx --filter FullyQualifiedName~TwoHostElsaClusterTests
```
