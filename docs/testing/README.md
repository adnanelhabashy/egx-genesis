# Test checkpoints

You test the running system every few issues, so nothing waits until the end.

1. The team finishes a group of issues.
2. Our automated tests run, and we do the same steps ourselves in a browser.
3. You get one short document here: how to start, what to click, what you should see.
4. If a step fails, it is fixed before the next group starts.

| Checkpoint | After | You can test | Guide |
|---|---|---|---|
| [1](checkpoint-01.md) | #190 | Login, Form Studio, Publish, Elsa Studio, no access without login | Run and checked |
| [2](checkpoint-02.md) | #177, #178 | Start a Form, the Human Task in the Task Inbox, complete it, the Business Record changes | Run and checked |
| [3](checkpoint-03.md) | #214, #215, #216, #217 | Studio shell and Drafts, Admin area, Review screen, Releases and Rollback | Run and checked |
| [4](checkpoint-04.md) | #75 | Phase 2 end: the Internal Disclosure flow end to end in the browser | Draft, not yet run |
| [5](checkpoint-05.md) | #79, #82, #243 | Partner administration screens, Partner scoping, Attachments, Notifications | Passed 2026-12-21 (run 2026-12-19; A4, A5, B4, E5 re-walked after their fixes) |
| [6](checkpoint-06.md) | #85 | Phase 3 end: the Partner Disclosure flow | Draft, not yet run |
| [7](checkpoint-07.md) | #97 | Phase 4 end: Endpoints, tokens, Data Operations, Incidents (API and integration demo) | Passed 2026-12-29 |
| [8](checkpoint-08.md) | #107 | Phase 5 end: Managed Tables, Grids, Pages, Dashboards, Themes, reports (builders demo) | Walked by Claude 2026-12-31 and 2027-01-01, not passed yet: 33 of 46 steps pass, 13 wait for the Telerik mirror and open Lane A issues |
| [9](checkpoint-09.md) | #248 | Phase 6 end: install and production from empty servers | Draft, not yet run |
| [10](checkpoint-10.md) | #165, #236, #237, #238 | Phase 7: plugins | Draft, not yet run |

A draft guide is written from the issues before the screens exist. When its issues merge, we walk every step in a browser, correct it, and mark it "Run and checked". Some early Phase 2 issues change only the database, so a checkpoint comes when there is something to see.

## Start the system

You need Docker running, .NET 10, Node 24 and Git Bash. Once only, run `dotnet dev-certs https --trust`.

```bash
scripts/try-it.sh
```

Wait for **Ready** (1 to 3 minutes). Press Ctrl+C to stop. `scripts/try-it.sh --reset` starts with an empty test database. It has its own database, so the automated tests do not touch your data.

Login theme: edit `docker/keycloak/themes/genesis`, then reload the login page; dev Keycloak (`start-dev`) does not cache themes.

The Studio, Review and the platform Admin area answer only on the platform domain, https://dev.localhost:5235 (ADR-0020). An Application's own screens answer on its subdomain, https://{slug}.dev.localhost:5235; opening a platform page there redirects you to the platform domain.

Creating or renaming an Application registers its Elsa Studio login (https://{slug}.dev.localhost:5237) on the `elsa-studio` Keycloak client (#363). An Application created before that change gets it after a rename, or by re-running the realm import.

The internet path of #76 is a deployment profile, not part of this dev loop: the gateway, its TLS
certificates and its upstreams are in [deployment](../deployment.md#the-internet-gateway-adr-0027-76),
and `node --test scripts/tests/gateway-allowlist.test.mjs` proves its allowlist on its own.

### API demo and secret store (checkpoint 7)

`scripts/try-it.sh` does not start OpenBao, the secret store that Data Sources need. Start it first, then run the demo from a second terminal once the system is **Ready**. The demo creates two Applications with Endpoints, Data Sources and an Incident; each run adds new ones and keeps your data. This OpenBao keeps secrets in memory only: after its container restarts, enter the secrets of older Data Sources again with **Rotate secret**, or run the demo again.

```bash
docker compose --profile openbao up -d --wait --no-recreate openbao
EGX_BASE_URL=https://dev.localhost:5235 node --test web/tests/api-demo.mjs
```

### Email (checkpoints 5 and 6)

The dev stack has no mail server, so invitation and notification emails go nowhere. For a checkpoint that reads email, run a local mail viewer and point Keycloak and the Worker at it (local only; nothing leaves the machine):

```bash
docker run -d --name egx-mailpit -p 127.0.0.1:1025:1025 -p 127.0.0.1:8025:8025 axllent/mailpit:v1.27
docker network connect egx-genesis_default egx-mailpit
token=$(curl -s -d client_id=admin-cli -d username=admin -d password=admin-dev-only -d grant_type=password \
  http://127.0.0.1:8080/realms/master/protocol/openid-connect/token | node -pe 'JSON.parse(require("fs").readFileSync(0)).access_token')
curl -s -X PUT -H "Authorization: Bearer $token" -H 'Content-Type: application/json' \
  -d '{"smtpServer":{"host":"egx-mailpit","port":"1025","from":"noreply@egx.example"}}' \
  http://127.0.0.1:8080/admin/realms/egx-genesis
Outbox__RelayHost=127.0.0.1 Outbox__RelayPort=1025 Outbox__FromAddress=noreply@egx.example scripts/try-it.sh
```

Read the mail at http://127.0.0.1:8025. `docker rm -f egx-mailpit` removes it.

## Test users

| User | Password | Who |
|---|---|---|
| `amira.hassan` | `amira-dev-only` | Creator in the HR Application |
| `sara.adel` | `sara-dev-only` | Platform Admin, may Publish |
| `ahmed.mahmoud` | `ahmed-dev-only` | Amira's manager in the HR Application |

Use a normal window for Amira and a private (incognito) window for Sara, so both stay logged in. These are throwaway users on your own machine.
