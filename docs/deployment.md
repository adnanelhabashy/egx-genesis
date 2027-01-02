# Deployment

Two or more identical application hosts behind one health-checked load balancer (ADR-0033,
ADR-0044), deployed one host at a time by plain, idempotent scripts.

| Component | Runs on | What it is |
|---|---|---|
| `deploy/compose.yml` | every application host | API + BFF, worker, Runtime bundle, Studio bundle (dev and test only) |
| `deploy/lb/compose.yml` | the load balancer host | HAProxy, configured by `deploy/lb/render.sh` (ADR-0052) |
| `deploy/gateway/compose.yml` | the internet edge | nginx with ModSecurity and OWASP CRS v4, TLS terminated here; configured by `deploy/gateway/render.sh` (ADR-0027, #76) |
| `deploy/gateway/partner/render.sh` | the partner edge segment | renders the deny-by-default partner Endpoint gateway; proxies only `/api/runtime/` (ADR-0019, ADR-0042, #96) |
| `scripts/deploy.sh` | CI or an operator | host-by-host rollout; calls `deploy/deploy-host.sh` per host |
| `scripts/two-host-smoke.sh` | CI and developers | proves failover, host-by-host deploy and idempotency on one engine |

## Routing

The load balancer keeps one server per host and decides by path:

| Request | Backend |
|---|---|
| `/bff/…`, `/api/…`, `/healthz`, the OIDC callbacks, everything else | the host's API |
| `/runtime/…` | the host's Runtime bundle |
| `/sign`, `/sign/{token}` | the host's Runtime bundle (the public Email Approval shell, ADR-0061) |
| `/studio/…` | the host's Studio bundle, only when `EGX_STUDIO_ENABLED=true` |
| `/internal/…` | blocked at the load balancer. Peer hosts call each other's private API addresses directly |

Every backend health-checks `/healthz` on each host once a second: two failed checks take a host
out of rotation, two good checks bring it back, and a request whose connection never opened is
retried on another host. A request already in flight to a host that dies can still fail: its
outcome is uncertain, so it is not replayed (ADR-0040). Each answer carries `X-Egx-Served-By`
with the host that served it. The gateway and the load balancer must not strip
`Content-Security-Policy`, `Strict-Transport-Security`, `X-Content-Type-Options`,
`Referrer-Policy`, `Permissions-Policy` or `Cross-Origin-Opener-Policy`.

## Attachments (ADR-0028, #79)

Every upload is type-checked from its bytes, stored under `quarantine/{applicationId}/{attachmentId}`
in SeaweedFS, and scanned by the worker. Only a `Clean` verdict copies the bytes to
`clean/{applicationId}/{attachmentId}`; pending, infected and failed files are a 404 to everyone.
The API and the worker each read the same settings; the worker additionally needs ClamAV.

- **Object storage.** `deploy/compose.yml` runs one SeaweedFS node per host with a named volume
  (`seaweedfs-data`) and an S3 port reachable only on the Compose network. Replication and backups
  are #109/#208; quarantine retention is #191.
- **Bucket.** `egx-attachments`; the store creates it on first upload. Objects are private and
  addressed only by the platform's own keys, never by the browser.
- **Scanner.** ClamAV over clamd INSTREAM, signatures from the internal mirror. A timeout, a closed
  connection or a partial reply is `Failed`, never `Clean`; the Attachment stays unopenable.

## Mayan EDMS document store (ADR-0059)

Attachments are stored in Mayan EDMS on SeaweedFS after the existing quarantine and ClamAV
scan; Mayan is never the authorization point for a Business Record. The services live in
`compose.yml` (dev/test) and `deploy/mayan/compose.yml` (servers); the implementation is T6.

### Where Mayan runs

`MAYAN_MODE` in `deploy/.env` decides it:

| Mode | Mayan | Use it for |
|---|---|---|
| `included` (default) | starts with Genesis from `deploy/compose.yml` | one Genesis server |
| `external` | runs on its own; Genesis gets its address and token | several Genesis servers, or Mayan on its own machine |
| `off` | none, and none of its settings are needed | a Genesis without an archive (see "Without Mayan") |

Several Genesis servers must share **one** Mayan. With one each, a file stored through one server
would be missing on the other, or its id would open another document. `deploy/deploy-host.sh`
therefore refuses `included`.

**One server, Mayan included:**

```
sh docker/mayan/fetch-models.sh
alias egx='docker compose -f deploy/compose.yml'
egx run --rm --no-deps worker migrate
egx up -d
```

**Mayan on its own.** On its machine, fill `AUTH_AUTHORITY` and the Mayan settings of
`deploy/.env.example` into `deploy/.env`. `MAYAN_BIND_ADDRESS` is the private address Genesis
reaches; the default, loopback, is not reachable from Genesis's containers. Put TLS in front of it, because documents and
the token travel over this connection, and never expose it to the internet or partner network.

```
sh docker/mayan/fetch-models.sh
alias mayan='docker compose --env-file deploy/.env -f deploy/mayan/compose.yml -f deploy/mayan/standalone.yml'
mayan up -d --wait mayan
mayan run --rm mayan-setup
mayan run --rm --no-deps --entrypoint cat mayan-setup /run/egx/mayan/service-token   # a secret
```

On every Genesis server set `MAYAN_MODE=external`, `MAYAN_BASE_URL` and `MAYAN_TOKEN`, then
deploy. The token survives restarts of Mayan. To replace it, run
`mayan run --rm -e EGX_MAYAN_ROTATE_TOKEN=true mayan-setup` and give Genesis the new one.

**Moving from included to its own.** Move the whole service, never single documents: Genesis
remembers each document by its Mayan id, and only a full copy keeps the ids, versions, text and
access rules. Genesis can stay up. Uploads wait and are pushed after the move; opening a stored
file and signing ask to retry.

1. Stop Mayan: `egx stop mayan mayan-redis mayan-storage mayan-postgres`. Let running text
   recognition finish first, since queued jobs are not copied.
2. `scripts/mayan-data.sh export egx-genesis mayan.tar` and copy the file to the new machine. It
   holds every document: keep it private and delete it at the end.
3. On the new machine use the **same** `MAYAN_SECRET_KEY`, `MAYAN_DB_PASSWORD`,
   `MAYAN_S3_ACCESS_KEY` and `MAYAN_S3_SECRET_KEY`, run
   `scripts/mayan-data.sh import egx-genesis-mayan mayan.tar`, then start Mayan as above.
4. Switch Genesis to `external` and start it with `egx up -d --remove-orphans`.
5. Open an old document and sign a new one. Only then remove the old volumes
   (`egx-genesis_mayan-postgres-data`, `egx-genesis_mayan-storage-data`,
   `egx-genesis_mayan-media`, `egx-genesis_mayan-token`); until then, going back means
   `MAYAN_MODE=included`, without the documents stored since the move.

Moving to another address for Mayan's own screens also needs the new address in Keycloak's `mayan`
client.

### Details

- **Services.** `mayan` (Mayan 4.12.2), `mayan-postgres` (PostgreSQL 14.15), `mayan-redis`
  (Redis 7.4.5), `mayan-storage` (SeaweedFS, files only), `mayan-storage-init` (idempotent bucket
  creation) and the one-shot `mayan-setup` provisioning job. The root
  `compose.yml` (dev/test) keeps Mayan's files in the shared `seaweedfs` instead. `mailpit`
  exists there only, as the SMTP sink; `deploy/mayan/compose.yml` has none and points Mayan's mailer at the internal EGX relay.
- **Buckets and identities.** SeaweedFS renders one S3 identity per configured bucket from the
  environment at start (`docker/seaweedfs/entrypoint.sh`) and refuses to start with none: the
  Genesis key can only read/write/list `egx-attachments`, the Mayan key only `mayan`; neither can
  cross buckets (verified against the pinned SeaweedFS, T6). On a server they are two separate
  stores. `seaweedfs-init` and `mayan-storage-init` create the buckets on a fresh volume.
- **OCR model.** `docker/mayan/fetch-models.sh` stages the pinned `tessdata_best` Arabic model
  from its immutable tag URL and verifies SHA-256
  `ab9d157d8e38ca00e7e39c7d5363a5239e053f5b0dbdb3167dde9d8124335896`; the file is gitignored
  and mounted read-only; Mayan's entrypoint copies it into the Tesseract data path and refuses
  to start without it. `MAYAN_OCR_LANGUAGE` defaults to `ara+eng` (verified: Arabic and English
  scans both OCR and search).
- **No bootstrap admin password survives.** The Mayan entrypoint wrapper refuses to start
  without an operator-supplied `MAYAN_ADMIN_PASSWORD` (12+ chars, from the secret provider);
  the image never auto-generates one and there is no default in either compose file. Rotate it
  per EGX password policy.
- **Service identity.** `mayan-setup` (`docker/mayan/setup.py`, idempotent) runs inside the
  Mayan image against the same database and media volume (no admin password, no HTTP call)
  and creates the non-superuser, non-staff `genesis-service` user, group and role with only
  the global permissions Genesis needs (document type/metadata type setup, document
  create/read, file/version download, OCR/content view, tags view, source view, signature
  view, ACL view). Mayan supports one authentication backend and Keycloak OIDC is primary, so
  password REST logins are unavailable: the job creates the identity's DRF API token once and
  writes it to a shared secret volume (`mayan-token`, file `/run/egx/mayan/service-token`,
  read by the API and worker via `Mayan__TokenFile`). The token is never printed, logged or in
  the repository. Routine Mayan roles receive none of these global permissions; Mayan-native
  document access is granted per object through ACLs (a global document-scoped permission
  such as `document_view` or `comment_view` would expose every document, so routine roles
  must not hold one). A Mayan superuser bypasses ACLs and can read Genesis-owned files: that
  is a documented, named, audited exception owned by EGX IT (ADR-0059).
- **Retention.** Genesis-owned document types are created with all four trash/delete fields
  null and re-read before use; the worker checks every mapped type every 5 minutes and opens
  an `attachment_document` Incident plus an audit row on drift.
- **Search readiness.** After a document is stored the worker checks that a token from its OCR
  text is found by Mayan full-text search; a bounded miss records an `attachment_document`
  Incident (`search_index_miss`). Rebuilding Mayan's search index is an administrative Mayan
  CLI task (`mayan-edms.py search_reindex`), not a REST call; Genesis does not fork Mayan.

- **Without Mayan.** Files and Signed Copies stay in `egx-attachments`, and signing, Email
  Approval and downloads work the same; the browser draws the PDF page to sign. Missing: OCR
  and search, previews of Word and Excel files, version history, and Mayan's metadata, tags
  and GPG state. A PDF that does not embed its Arabic font may not show that text while
  signing. Switching Mayan on later pushes the existing files to it. Signed Copies made before
  a switch, in either direction, stay readable through Genesis but are not copied into Mayan.
  Email approval links sent before a switch stop working: reissue them.
- **Images.** `mayanedms/mayanedms:v4.12.2@sha256:03f7f43a686433e7dfc1151c3df37d8c376149e59b026008a5e846e578f03747`
  (GPL-2.0; overlay only, no source fork), its PostgreSQL `14.15-alpine3.21` and Redis
  `7.4.5-alpine3.21`, all pinned by digest. Mayan's files are in the bucket `mayan` of
  its own SeaweedFS 4.57 over S3 (path-style).
- **Memory.** Measured on the T3 proof: Mayan about **3.567 GiB idle** and **3.989-4.301 GiB**
  during an upload/OCR/index burst (Docker-reported, 23.47 GiB VM, local observation, not a
  capacity benchmark). Plan about **4 GB for Mayan alone** on top of its PostgreSQL and Redis
  and the existing host services.
- **OCR and search.** Required overlay: `tessdata_best` Arabic model at the Arabic tessdata
  path and 300 DPI PNG page rendering. Arabic OCR is font/segmentation sensitive; see
  `docs/research/mayan-feature-list.md` for the measured limit. Search-index readiness is
  verified after ingestion.
- **Retention and trash.** Genesis-owned document types are created with all four
  trash/delete period fields explicitly null (Mayan's default is 30 days) and a reconciliation
  check alerts on drift. Signing adds a new Mayan version; originals and Submission- or
  Signature-referenced files are never deleted by retention or trash. Existing clean objects
  in `egx-attachments` are not deleted; that is a separate, user-approved operator step.
- **Secrets.** Mayan's S3 credentials and service-identity token are Secret References injected
  at deploy time (deploy `.env` from the provider / OpenBao), never in the repository.
- **Keycloak.** Mayan has its own OIDC client in the `egx-genesis` realm; its login is for EGX
  document-admin roles and future DMS use. Genesis-owned documents are granted only to the
  Genesis service identity, so other Mayan users see none of them.
- **Email.** Email Approval uses Genesis's outbox and relay (ADR-0037/0061); Mayan's own mailer
  points at the internal relay. Mailpit is the dev/test sink in `compose.yml` only.
- **Settings.** Genesis reads `Mayan__BaseUrl`, `Mayan__Username`, `Mayan__TokenFile` (or
  `Mayan__Token`), `Mayan__SourceId`, `Mayan__OcrLanguage`; an empty `Mayan__BaseUrl`
  runs Genesis without Mayan (see "Without Mayan"). `MAYAN_MODE` fills these in through
  `deploy/mayan/*.env`, and `deploy/.env.example` lists every key. Mayan's S3 credentials and OIDC
  client secret are separate Secret References. Signing waits briefly for Mayan's asynchronous file creation before failing (optional `Signatures__FileReadyTimeoutMs`,
  default 10000, and `Signatures__FileReadyPollMs`, default 300; a timeout keeps the claim
  retry-safe and never uploads a second signed copy). Mayan's OIDC client in the
  Keycloak realm redirects to `http://localhost:8001/oidc/callback/` in dev (T7 verified the
  live Keycloak OIDC login and screens against the pinned image).
  **Split public/internal Keycloak (T26/#146).** `MAYAN_OIDC_INTERNAL_AUTHORITY` lets Mayan's
  container reach Keycloak's token, UserInfo and JWKS endpoints on the private network while the
  browser authorizes against `AUTH_AUTHORITY`. Keycloak must then advertise one fixed public
  issuer: set Keycloak's Hostname / Frontend URL (`KC_HOSTNAME` in the dev `compose.yml`, or the
  equivalent server/realm setting on external Keycloak) to the `AUTH_AUTHORITY` origin. Without a
  fixed hostname an auth code started at the public host issues tokens whose issuer does not
  match the internal UserInfo call, and Mayan's `/oidc/callback/` fails with 401 at UserInfo and
  500 at the callback. With the hostname set, the stock Mayan OIDC client signs in; no overlay
  patch or extra token parsing is needed, and the standard signature, expiry and nonce checks
  (plus the audience/issuer accepted by the OIDC provider) remain in force. Verified live in
  English and Arabic on the pinned Mayan image with split origins.
- **Genesis look overlay (T7).** `docker/mayan/overlay/` is mounted read-only at
  `/opt/egx-overlay-src`, copied to `/opt/egx-overlay` at container start and selected with
  `MAYAN_COMMON_EXTRA_APPS_PRE=[egx_mayan_overlay]` + `PYTHONPATH=/opt/egx-overlay`. It carries
  the Genesis login/topbar templates, local CSS/SVG assets (no CDN or remote font), and the
  Arabic catalog `locale/ar/LC_MESSAGES/django.po` (compiled to `.mo` at boot by
  `compile_mo.py`; 648 missing strings filled, 10 product/technical names kept in Latin).
  `mayan-setup` also deletes Mayan's `AutoAdminSingleton` row so the install banner never
  displays the bootstrap admin password, and password reset is disabled because OIDC is the
  login. The `fundraisers` promotional card is rendered empty (it loaded remote images).
  Contrast check: `node docker/mayan/overlay/check_contrast.mjs` (WCAG 2.2 AA). Evidence:
  `docs/research/mayan-t7-verification.md`.
  The overlay also replaces the list filter (words, date, signed only) and makes the document
  preview page through the clicked document instead of the whole list.
- **Shared Signed Copies (opt-in, ADR-0059).** `MAYAN_SHARE_SIGNED_COPIES=true` lets every Mayan
  user view and download all Signed Copies, whatever their Genesis permissions. Default `false`.
  After changing it, recreate `mayan` and run `mayan-setup`; `false` removes the grants.
- **Genesis endpoints.** `GET /api/attachments/{id}` serves the Mayan file once stored;
  `/preview`, `/versions`, `/ocr`, `/details` (metadata, tags, retention, GPG signature state)
  and `/api/attachments/search?q=` proxy through Genesis authorization; a task-scoped request
  adds `taskId=` and is pinned to that task's Record, field and hidden-field snapshot. A Clean
  Attachment awaiting its push reports `documentState: "Processing"` on `/status`; Mayan being
  down answers a retryable 503 `document_store_unavailable` with no stale bytes.

## Application Packages (#224, ADR-0035)

An Admin exports any Release as a credential-free zip with
`POST /api/admin/applications/{applicationId}/packages?releaseNo={n}`. The response is
`application/zip` with `Content-Disposition: attachment; filename="{slug}-{releaseNo}.zip"`.
Each successful export appends a `package.exported` audit row with the Application id, Release
number and manifest `contentSha256`.

The zip contains `manifest.json` and one `definitions/{kind}/{key}.json` per pinned Definition
Version. The manifest is UTF-8 JSON without indentation: `packageVersion`, the Application
`key` (slug) and `name`, `releaseNo`, `definitions` (`kind`, `key`, `version`), `workflows`
(`key`, `versionId`), `plugins` (`[]` in this phase) and `contentSha256`. The hash is the
lowercase SHA-256 of the manifest with `contentSha256` set to `""` followed by every
`definitions/*.json` entry in ordinal path order, so the same Release exports the same bytes.
Entries carry a fixed timestamp.

The package holds data only: it never reads or includes Memberships, role grants, Data Sources
or their Secret References, or Business Records. When the requested Release is the active one,
each pinned Form Version is validated against the schema allowlist before any bytes are
written; an invalid active Release answers 409 `release_invalid` with the errors. Unknown
Applications or Releases answer 404 `release_not_found`, and a missing pinned Version answers
409 `release_incomplete`.

## Configuring a host

`deploy/.env.example` lists every key. On a host the file is `deploy/.env`, filled from the
deployment's secret provider and never committed (ADR-0039).

| Key | Purpose |
|---|---|
| `PLATFORM_DOMAIN`, `ASPNETCORE_ENVIRONMENT` | the platform domain Applications are subdomains of (ADR-0020) |
| `ACCESS_CONNECTION_STRING`, `APPLICATIONS_CONNECTION_STRING`, `AUDIT_CONNECTION_STRING`, `RECORDS_CONNECTION_STRING`, `REPORTING_CONNECTION_STRING` | the corresponding module runtime roles (ADR-0005; `egx_reporting` reads Reporting Views for Reports, #118) |
| `AUDIT_READER_CONNECTION_STRING` | the SELECT-only `egx_audit_reader` login: the Admin audit search and chain verification (#240), the Task Inbox's cross-Application read and the worker's audit job. The writer role never reads |
| `APPLICATIONS_APP_CONNECTION_STRING` | the `egx_app` login for the one Publish transaction across modules (ADR-0053) |
| `OUTAGE_NOTICES_CONNECTION_STRING` | the `egx_app` login for the Outage Notice close transaction across Applications and Workflows (#111, ADR-0033) |
| `WORKFLOWS_CONNECTION_STRING` | the Workflows runtime role on the shared PostgreSQL database, using the same database on every host |
| `ENDPOINTS_CONNECTION_STRING` | the `egx_app` login the dispatcher uses for its cross-module transaction (#87); it switches to each module role |
| `ENDPOINTS_RETENTION_CONNECTION_STRING` | the dedicated `egx_retention` login that deletes expired idempotency rows across Applications (#87) |
| `INTEGRATIONS_CONNECTION_STRING` | the integrations module role: Data Sources and their Secret References (#246). Never a superuser |
| `OPENBAO_URL`, `OPENBAO_TOKEN` | the OpenBao endpoint Data Sources resolve from, and its token. Empty fails resolution closed. Dev-mode only until #230 supplies custody |
| `MIGRATIONS_CONNECTION_STRING` | the `egx_deploy` login used only by `scripts/deploy.sh`'s one-shot `worker migrate` run (`SET ROLE egx_migrator`) |
| `MIGRATIONS_WORKFLOWS_CONNECTION_STRING` | optional migration-capable connection for the Elsa and Quartz schemas; defaults to `WORKFLOWS_CONNECTION_STRING` |
| `ATTACHMENTS_ENDPOINT`, `ATTACHMENTS_BUCKET`, `ATTACHMENTS_REGION` | the host-local SeaweedFS S3 service (ADR-0028, #79). The endpoint is the Compose service address and is never published; the bucket defaults to `egx-attachments` and is created on first upload. Region is the SigV4 signing region |
| `ATTACHMENTS_ACCESS_KEY`, `ATTACHMENTS_SECRET_KEY` | the SeaweedFS S3 identity. Empty accepts any credential (development only); a deployed host configures an identity and keeps the secret in `.env` (ADR-0039) |
| `ATTACHMENTS_CLAMAV_HOST`, `ATTACHMENTS_CLAMAV_PORT` | the worker's ClamAV daemon (or the internal AV gateway, #40). Loopback and 3310 by default; signatures come from the internal mirror (ADR-0010) |
| `SIGNATURE_IMAGE_KEY_REFERENCE`, `SIGNATURE_IMAGE_KEY` | ADR-0060: the Secret Reference the API resolves for Saved Signature Images (default `SignatureImageKey`, read as `Secrets:SignatureImageKey`) and its 32-byte AES-256 value (base64 or `0x`-hex). Never committed; set from the secret provider. Missing/invalid fails closed |
| `EMAIL_DESIGNER_DELIVERY_KEY_SECRET`, `EMAIL_DESIGNER_DELIVERY_KEY` | ADR-0061: the Secret Reference for sealing rendered Email Approval deliveries (default `EmailDesigner:DeliveryKey`, read as `Secrets:EmailDesigner:DeliveryKey`) and its 32-byte AES-256 value. Needed by the API (designer test send) and the worker (outbox send) |
| `EMAIL_APPROVAL_BASE_URL`, `EMAIL_APPROVAL_TOTP_KEY_SECRET`, `EMAIL_APPROVAL_TOTP_KEY` | ADR-0061/T9: absolute public base URL template of the External Application host that serves the `/sign/{token}` confirm page (`{slug}` is replaced with the Application's slug, so the link stays on that Application's host), the Secret Reference for sealing per-user TOTP secrets (default `EmailApproval:TotpKey`, read as `Secrets:EmailApproval:TotpKey`) and its 32-byte AES-256 value; the API and the worker build the link-only approval email from the base URL; only the API needs the TOTP key |
| `OUTBOX_RELAY_HOST`, `OUTBOX_RELAY_PORT` | EGX's mail relay, the only outbound email path (ADR-0037). Port defaults to 587. Empty host disables the relay worker; nothing is sent |
| `OUTBOX_FROM_ADDRESS` | the `From` address on every notification email; plain text only, no attachments or HTML |
| `OUTBOX_RELAY_USERNAME`, `OUTBOX_RELAY_PASSWORD_SECRET` | optional SMTP username, and the **secret reference** whose value is the relay password (ADR-0046). The password is resolved from `Secrets:<reference>` at send time and never stored, logged or written to the outbox |
| `PLATFORM_HOSTS`, `PLATFORM_INTERNAL_CLIENT_ID`, `PLATFORM_INTERNAL_CLIENT_SECRET` | the private API addresses for Release refresh and the platform-internal Service Identity's Keycloak client (ADR-0045, ADR-0032). The worker validates those tokens against `AUTH_AUTHORITY`; a token with the wrong audience, an ordinary Service Identity, or no token gets 401/403 |
| `PLATFORM_RUNTIME_AUDIENCE` | the audience the platform-internal and Service Identity clients carry (default `egx-api`) |
| `AUTH_AUTHORITY`, `AUTH_CLIENT_ID`, `AUTH_CLIENT_SECRET` | the Keycloak realm and the BFF's confidential client (ADR-0014) |
| `AUTH_ADMIN_CLIENT_ID`, `AUTH_ADMIN_CLIENT_SECRET` | a dedicated confidential client with only `realm-management` `view-clients` and `manage-clients`, used to register each Application's redirect URI (#218). The BFF client needs no realm role |
| `AUTH_MANAGE_USERS_CLIENT_ID`, `AUTH_MANAGE_USERS_CLIENT_SECRET` | a separate confidential client with only `realm-management` `view-users` and `manage-users`, used by the API and the worker's access review job to invite, disable and end Partner users' sessions (#242). It never registers redirect URIs |
| `KEYCLOAK_ADMIN_BASE_URL`, `KEYCLOAK_ADMIN_REALM`, `KEYCLOAK_ADMIN_CLIENT_ID`, `KEYCLOAK_ADMIN_CLIENT_SECRET`, `USER_STATUS_POLL_SECONDS` | read-only confidential client (`realm-management` `view-users`, `view-realm`, `view-events`) used by the API's Personal API Token status cache and the worker's `KeycloakStatusListener` (`Keycloak:Admin*` and `UserStatus:PollSeconds`, default 15 s, #245). Leave `KEYCLOAK_ADMIN_BASE_URL` or `KEYCLOAK_ADMIN_CLIENT_SECRET` empty to disable the listener; cache entries still expire at 5 minutes and fail closed on Keycloak outage. The client secret comes from the environment or a secret file, never `appsettings` |
| `AUTH_SESSION_EXTERNALIDLEMINUTES`, `AUTH_SESSION_INTERNALIDLEHOURS` | idle session timeouts: 30 minutes on Application subdomains, 8 hours on the platform host (#192) |
| `AUTH_KEYRING_DIR`, `AUTH_KEYRING_CERTIFICATE_PASSWORD` | Data Protection key ring shared by every host, holding `egx-keyring.pfx`. The directory must be writable and the certificate readable by the API's uid 1654 |
| `EGX_ASSETS_DIR` | shared filesystem directory mounted on every host, separate from the key ring. Bundle containers publish content-hashed assets here before serving HTML. Keep assets for HTML still in use, including rollback versions. Studio and Runtime use separate directories |
| `EDGE_KNOWN_PROXIES`, `EDGE_KNOWN_NETWORKS` | the load balancer, the only source of trusted `X-Forwarded-*` headers. Empty means every forwarded header is ignored |
| `EDGE_GATEWAY_SOURCES` | the internet gateway, the only source whose `X-Egx-Edge: gateway` header is read (`Edge:GatewaySources`). Comma-separated CIDRs; empty means the header is ignored everywhere |
| `EGX_PARTNER_GATEWAY_SOURCES` | the partner gateway hosts' addresses as the load balancer sees them (not the partner client networks), the only source whose `X-Egx-Partner-Gateway: 1` header the load balancer keeps (`deploy/lb/compose.yml`). Space- or comma-separated CIDRs; empty strips the header everywhere |
| `PARTNER_GATEWAY_QUOTA_PER_WINDOW`, `PARTNER_GATEWAY_WINDOW_SECONDS`, `PARTNER_GATEWAY_NODES` | per-Partner Runtime quota split across API hosts (ADR-0042, `PartnerGateway__QuotaPerWindow`/`WindowSeconds`/`Nodes`): each node allows `quota / nodes`, minimum 1. Defaults 100000, 60 and 1 |
| `OpenTelemetry:OtlpEndpoint` | the OTLP gRPC collector endpoint, e.g. `http://otel-collector:4317`. Empty registers no exporter, so every host starts and serves with no collector (ADR-0010); a configured collector that is down never blocks a request. The API, worker and Studio identify themselves as `egx-api`, `egx-worker` and `egx-studio` |
| `EGX_REGISTRY`, `EGX_IMAGE_TAG` | where the images come from; unset uses local images |
| `EGX_BIND_ADDRESS`, `API_PORT`, `RUNTIME_PORT`, `STUDIO_PORT` | the private host address and ports reachable by the load balancer. Ports default to 8080, 8081 and 8082. The default bind is loopback; for multiple hosts use a private interface. Allow the load balancer and private peer hosts to reach the API port. Restrict the bundle ports to the load balancer |

TLS is terminated by the gateway in front of the load balancer (ADR-0046, issue #110), so run the
stack behind that gateway. Set `EGX_GATEWAY_SOURCES` on the load balancer to the gateway's
source addresses or CIDRs as seen by HAProxy, separated by spaces. The gateway preserves the
browser's `Host` and replaces both forwarded headers with the client scheme and client address.
HAProxy only passes those headers from configured gateways. Set `EGX_LB_BIND_ADDRESS` to the
private interface if the gateway is remote, and limit ingress to the gateway.
`EGX_LB_IMAGE` accepts a digest-pinned reference to the internal HAProxy mirror.

### The internet gateway (ADR-0027, #76)

`deploy/gateway/compose.yml` runs the only surface the internet reaches: nginx with ModSecurity
and OWASP CRS v4, TLS terminated there, deny-by-default. `deploy/gateway/render.sh` renders
`deploy/gateway/nginx.conf.template` at container start from:

| Key | Purpose |
|---|---|
| `EGX_EXTERNAL_HOSTS` | the External Applications' public host names, comma-separated. Any other host, `PLATFORM_DOMAIN` included, has no server block and answers 404 |
| `EGX_GATEWAY_UPSTREAM` | the internal load balancer, `host:port` |
| `EGX_KEYCLOAK_URL` | Keycloak's public URL; its host gets a server block that serves only `/realms/egx-genesis/*` and `/resources/*` |
| `EGX_KEYCLOAK_UPSTREAM` | Keycloak's private address, `host:port` |
| `EGX_GATEWAY_TLS_DIR` | directory holding `tls.crt` and `tls.key`; no certificate is stored in the repository |
| `EGX_GATEWAY_HTTPS_PORT` | host port published for 443, default 8443 |

The allowlist is `/signin-oidc`, `/signout-callback-oidc`, `/bff/*`, `/runtime/*`, `/assets/*`,
`/healthz`, the Runtime client routes (`/`, `/tasks`, `/records/*`, `/privacy`) and the Runtime
API prefixes (`/api/forms`, `/api/records`, `/api/tasks`, `/api/attachments`, `/api/lookups`,
`/api/notifications`, `/api/partner`, `/api/receipts`, `/api/outage`, `/api/account`,
`/api/csp-report`, `/api/runtime/context`, `/api/runtime/entry-points`, `/api/delegations`).
Studio, Elsa Studio, the Admin API, the platform Task Inbox and `/internal` have no route.
ModSecurity settings live in `deploy/gateway/modsecurity/override.conf`.

Every proxied request carries `X-Egx-Edge: gateway`, replacing any value the caller sent. The API
honours that header only from `EDGE_GATEWAY_SOURCES` (comma-separated CIDRs, `Edge:GatewaySources`
in `deploy/compose.yml`): gateway traffic to the platform domain, or to an Application whose
`external` flag is false, answers 404 `external_application_only`. `/internal` and `/healthz`
stay exempt. The Admin marks an Application External with
`PUT /api/admin/applications/{slug}/external` `{"external": true}`; the flag and its
`application.external_changed` audit row commit together.

`EDGE_GATEWAY_SOURCES` names the hop the API actually sees, checked against the address the
connection arrived from before any `X-Forwarded-*` rewrite: the client's forwarded address is
never what the decision uses. Point `EGX_GATEWAY_UPSTREAM` at the Application hosts' API
addresses when the gateway proxies them directly, or at the load balancer when one is in
between — then `EDGE_GATEWAY_SOURCES` is the load balancer's address and the load balancer's own
`EGX_GATEWAY_SOURCES` must trust the gateway, so HAProxy forwards the gateway's
`X-Forwarded-For`. A source that names the internet client instead of the last internal hop
disables the gate for every request.

`node --test scripts/tests/gateway-allowlist.test.mjs` renders this gateway with a throwaway
certificate and local upstreams, and checks the allowlist, the Keycloak routing, the CRS block
and the 404s.

To deploy Studio in a test environment, set `ASPNETCORE_ENVIRONMENT=Test` and
`COMPOSE_PROFILES=studio` on each host, and enable `EGX_STUDIO_ENABLED=true` with a Studio address
for every host in the load balancer inventory. The Studio image accepts only `Development` or
`Test`.

### The partner gateway (ADR-0019, ADR-0042, #96)

Partner systems reach Endpoints only over EGX's leased lines/site-to-site VPNs through a gateway
in a separate network segment that forwards approved calls to the internal load balancer.
`deploy/gateway/partner/render.sh` renders `deploy/gateway/partner/nginx.conf.template` to a
complete `nginx.conf`; the deployment command is:

```bash
sh deploy/gateway/partner/render.sh > /etc/nginx/nginx.conf && nginx -t -c /etc/nginx/nginx.conf
```

| Key | Purpose |
|---|---|
| `EGX_GATEWAY_UPSTREAM` | the internal load balancer, `host:port` |
| `EGX_GATEWAY_SOURCES` | allowed partner network CIDRs, comma-separated; one `allow` per source followed by `deny all` |
| `EGX_GATEWAY_CERT`, `EGX_GATEWAY_KEY` | TLS certificate and key paths inside the container |
| `EGX_GATEWAY_IP_RATE`, `EGX_GATEWAY_IP_BURST` | per-client-IP nginx rate (e.g. `30r/s`) and burst integer (ADR-0042's flood guard) |

The rendered server binds `8443 ssl` with TLS 1.2/1.3 and is deny-by-default: only
`location /api/runtime/` proxies to `EGX_GATEWAY_UPSTREAM` (with the per-IP `limit_req`); the
catch-all answers 404. The BFF, Admin API, Studio, Elsa Studio and `/internal` have no route.
Every proxied call carries `X-Egx-Partner-Gateway: 1`, replacing any value the caller sent. The
load balancer keeps that header only from `EGX_PARTNER_GATEWAY_SOURCES` (wired in
`deploy/lb/compose.yml` and `deploy/lb/render.sh`) and deletes it from every other source.

The API enforces the per-Partner quota divided across `PARTNER_GATEWAY_NODES` API hosts
(ADR-0042): a `/api/runtime` request past the window answers 429 with `Retry-After` equal to
`PARTNER_GATEWAY_WINDOW_SECONDS`, body `{ "error": "rate_limited" }`, and one Warning per 429
from category `EgxGenesis.Api.PartnerRateLimiting` that never includes the `Authorization`
header or token text. A gateway-marked caller must resolve to a Partner User in
`access.partner_users` (otherwise 403 `partner_required`) or a Service Identity bound to a
Partner (otherwise 403 `service_identity_forbidden`); a Partner-bound Service Identity may call
the Endpoints it is granted. Partner scoping applies to every gateway call (ADR-0022), and a
record owned by another Partner answers 404 `record_not_found`. Internal `/api/runtime` callers
without the gateway marker keep #86's behaviour. `node --test scripts/tests/partner.test.mjs`
renders the gateway and checks its allowlist, source guards and the load balancer's header
stripping.

### Keycloak realm provisioning (#222)

Each environment renders its Keycloak realm from `deploy/keycloak/realm.template.json` using
`deploy/keycloak/render.sh` with secrets supplied from the environment (never committed;
`deploy/keycloak/*.rendered.json` is gitignored), then verifies the imported realm with
`deploy/keycloak/verify.sh`:

```bash
sh deploy/keycloak/render.sh > /tmp/egx-realm.json
# Import /tmp/egx-realm.json into Keycloak, then verify:
bash deploy/keycloak/verify.sh --realm-file /tmp/egx-realm.json
```

| Key | Purpose |
|---|---|
| `PLATFORM_DOMAIN` | platform root domain; BFF registers `https://{PLATFORM_DOMAIN}/signin-oidc` for the shell and `https://{appSlug}.{PLATFORM_DOMAIN}/signin-oidc` per Application (exact URIs only; #218 updates Applications dynamically) |
| `BFF_CLIENT_SECRET` | confidential internal `bff` client secret |
| `BFF_EXTERNAL_CLIENT_SECRET` | confidential internet-gateway `bff-external` client secret |
| `ELSA_STUDIO_CLIENT_SECRET` | confidential `elsa-studio` client secret (test environments only, ADR-0035) |
| `EGX_DIRECTORY_CLIENT_SECRET` | `egx-directory` service account (`realm-management`: `view-users` only) |
| `EGX_MANAGE_USERS_CLIENT_SECRET` | `egx-manage-users` service account (`realm-management`: `view-users`, `manage-users` only) |
| `EGX_KEYCLOAK_ADMIN_CLIENT_SECRET` | `egx-keycloak-admin` service account (`realm-management`: `view-clients`, `manage-clients` only) |
| `EGX_USER_STATUS_CLIENT_SECRET` | `egx-user-status` service account (`realm-management`: `view-users`, `view-realm`, `view-events` only) |
| `PLATFORM_INTERNAL_CLIENT_SECRET` | `platform-internal` Service Identity (`egx-api` audience; no `realm-management` roles) |
| `LDAP_HOST`, `LDAP_BIND_DN`, `LDAP_BIND_CREDENTIAL`, `LDAP_USERS_DN`, `LDAP_GROUPS_DN` | read-only Active Directory `egx-ad` federation (`ldaps://{LDAP_HOST}:636`, `department`/`manager` mappers, `group-ldap-mapper`, 24 h full / 1 h changed sync) |
| `SMTP_HOST`, `SMTP_USER`, `SMTP_PASSWORD` | realm mail relay (`port=587`, `starttls=true`, `from=no-reply@{PLATFORM_DOMAIN}`, `resetPasswordAllowed=true`, locales `ar`/`en`) |

The realm's `browserFlow` stays `browser` so internal Admins (`egx-admins`, mapped from the AD
group to the `egx-admins` realm role) and Creators log in through `bff` and `elsa-studio`
without being blocked. The internet-gateway client `bff-external` overrides its browser flow
via `authenticationFlowBindingOverrides.browser` to `browser-partner-mfa`, which requires OTP
(`auth-otp-form`) when `partner_id` is set and refuses `egx-admins`. Both BFF clients and
`elsa-studio` expose `groups` in ID and access tokens (`id.token.claim=true`,
`access.token.claim=true`).

Creating a Personal API Token needs an MFA login (ADR-0031), which the platform reads from the ID
token's `amr` claim. Two settings supply it (#476): the OTP step carries an authenticator reference
(`partner-otp`: value `otp`, max age 28800 s, the realm's SSO session lifetime) and both BFF clients
have the `oidc-amr-mapper`. A realm imported before #476 has neither, so apply both by hand
(Authentication → `browser-partner-mfa` → OTP Form → settings; Clients → `bff` and `bff-external` →
dedicated scope → Add mapper → Authentication Method Reference), then run `verify.sh`, which checks
them. The login in which a user first sets up their authenticator does not count as MFA; they sign
out and in again with a code.

The realm's user profile also declares `partner_id` for admins only (#480), and `verify.sh` checks
that declaration and refuses a profile whose `unmanagedAttributePolicy` lets users edit undeclared
attributes. A realm imported before #480 lacks the declaration, so Keycloak drops the attribute and
an invite answers an error after deleting the user it just created. To update an existing realm by
hand, open **Realm settings → User Profile → Attributes**, add an attribute named `partner_id`,
mark it multivalued, give **View** and **Edit** to **Admin** only (never **User**), save, then run
`verify.sh`. Once the declaration is in place, the hourly `AccessReviewJob` fixes earlier Partner
Users: for each user whose Keycloak `partner_id` is missing or different it stores the current
Partner id and writes one `partner.mfa_enforced` audit row (actor `system`).

### Ending sessions (OIDC back-channel logout and revalidation)

Configure the Keycloak `bff` client's **Backchannel Logout URL** as
`https://{PLATFORM_DOMAIN}/bff/backchannel-logout` (and
`https://{appSlug}.{PLATFORM_DOMAIN}/bff/backchannel-logout` for each Application subdomain; #222
carries the exact per-environment URI in the realm template). Keycloak posts a signed RS256
`logout_token` to that URL on logout or session revocation; the endpoint is anonymous and exempt
from CSRF, verifies the signature against `{AUTH_AUTHORITY}/protocol/openid-connect/certs` plus
`iss`, `aud`, `exp`, a two-minute `iat` window, the back-channel `events` claim and a one-time
`jti`, and rate-limits each caller IP to 10 requests per minute (HTTP 429 above that).

Every five minutes (or immediately after an Admin revokes a role or membership) the BFF exchanges
the session's `refresh_token` at Keycloak; a valid refresh rotates the stored access, refresh and
ID tokens without extending the 8-hour absolute session lifetime, and `invalid_grant` or a
provider outage ends the session. The realm's SSO session idle and max lifetimes
(`ssoSessionIdleTimeout`, `ssoSessionMaxLifespan`) are 28,800 seconds (8 hours), matching the
platform host's internal idle limit so Keycloak does not end an active internal session first.
`/bff/logout` deletes every session sharing the Keycloak `sid`. The worker's
`BffSessionCleanupService` deletes expired session rows once a minute through
`access.prune_expired_bff_sessions(now)`.

### Data Source secrets (OpenBao)

A Data Source (#246) stores only a reference, `bao://secret/data/applications/{applicationId}/{key}`;
the credential itself lives in OpenBao. `deploy/compose.yml` and the root `compose.yml` include an
`openbao` service under the `openbao` profile, pinned as
`quay.io/openbao/openbao:2.7.3@sha256:ba4b133eb9586630024e71a617e66f37f29cc3534cdd46a6233e098ceded8dc9`.
It runs `server -dev`: every secret is in memory and the store unseals itself with the throwaway
token `openbao-dev-only`, so it is for development and test only. Production custody — persistent
storage, unseal, backups and the least-privilege `application-<applicationId>` policy — is
[#230](https://github.com/adnanelhabashy/egx-genesis/issues/230).

The API resolves through `Integrations:OpenBao:Url` / `Integrations:OpenBao:Token` and caches a
successful resolution for `Integrations:SecretCacheSeconds` (default 30). An outage inside that
window serves the cached value; after it the Test run answers 503 `secret_store_unavailable`.
There is no configuration fallback: a missing or unreachable store never becomes an empty
credential. `scripts/test.sh --all` starts the profile for the `Suite=All` OpenBao proof.

### Preparing the database: bootstrap and migrations

Every environment reaches PostgreSQL the same way: a DBA runs `docker/postgres/bootstrap.sql`
once per database, and then every schema change goes through numbered SQL files in
`docker/postgres/migrations/` (`001_…`, `002_…`, ordered by numeric prefix).

**1. One-time DBA bootstrap.** Run `bootstrap.sql` as a database superuser with psql variables
holding the login passwords or SCRAM-SHA-256 verifiers. The file contains no literal passwords,
creates the roles if missing, and leaves existing passwords unchanged so re-running it never
breaks a live login:

```bash
psql -h 127.0.0.1 -U egx_admin -d egx_genesis -v ON_ERROR_STOP=1 \
  -v applications_verifier="$EGX_APPLICATIONS_VERIFIER" \
  -v access_verifier="$EGX_ACCESS_VERIFIER" \
  -v records_verifier="$EGX_RECORDS_VERIFIER" \
  -v workflows_verifier="$EGX_WORKFLOWS_VERIFIER" \
  -v rules_verifier="$EGX_RULES_VERIFIER" \
  -v integrations_verifier="$EGX_INTEGRATIONS_VERIFIER" \
  -v endpoints_verifier="$EGX_ENDPOINTS_VERIFIER" \
  -v audit_verifier="$EGX_AUDIT_VERIFIER" \
  -v deploy_verifier="$EGX_DEPLOY_VERIFIER" \
  -v app_verifier="$EGX_APP_VERIFIER" \
  -v ddl_verifier="$EGX_DDL_VERIFIER" \
  -v reporting_verifier="$EGX_REPORTING_VERIFIER" \
  -v audit_reader_verifier="$EGX_AUDIT_READER_VERIFIER" \
  -v retention_verifier="$EGX_RETENTION_VERIFIER" \
  -f docker/postgres/bootstrap.sql
```

| Role | Purpose |
|---|---|
| `egx_migrator` | `NOLOGIN INHERIT`; member of every module role; owns the `platform`, `audit` and `email` schemas and every migrated table |
| `egx_deploy` | `LOGIN NOINHERIT`; member of `egx_migrator` with `INHERIT FALSE, SET TRUE`, so the migration runner must `SET ROLE egx_migrator` |
| `egx_<module>` | runtime logins (`applications`, `access`, `records`, `workflows`, `rules`, `integrations`, `endpoints`); each reaches only its own schema. `egx_audit` has `INSERT` on `audit.audit_records` only — no `SELECT`, `UPDATE`, `DELETE` or `DROP` |
| `egx_app` | `LOGIN NOINHERIT`, member of the seven appending module roles with `INHERIT FALSE, SET TRUE` (#220); never a member of `egx_audit` or `egx_migrator` |
| `egx_ddl` | `LOGIN NOINHERIT NOBYPASSRLS`, owns `reports` (and later `app_*` schemas), has `CREATE` on the database and `USAGE` on `records` |
| `egx_reporting`, `egx_audit_reader` | read-only reporting login and audit-chain verifier/forwarder login |
| `egx_retention` | `LOGIN NOINHERIT NOBYPASSRLS`; deletes expired idempotency rows across Applications (#87) |

Upgrading a database that predates T24 needs no manual GRANT: `worker migrate` calls
`EnsureModuleSchemasAsync`, which keeps an existing `email` schema owned by `egx_ddl`, grants `egx_migrator` ALL with
grant option (so migration 055 can create tables and grant) and grants `USAGE` to `egx_audit`
and `egx_workflows`; a fresh bootstrap owns `email` by `egx_migrator` and grants the same
runtime roles.

**2. Versioned migrations on every deploy.** `scripts/deploy.sh` runs
`docker compose run --rm --no-deps worker migrate` once on the first host before draining any
host (expand-then-contract, ADR-0044). The worker opens `Migrations__ConnectionString` as
`egx_deploy`, takes `pg_advisory_lock(580002)`, and applies any unapplied
`/app/migrations/*.sql` file in its own transaction while recording its SHA-256 in
`platform.schema_migrations`. A changed checksum or a forbidden role/database/extension/schema
statement aborts before anything new runs. Migration files must not contain roles, schemas,
extensions or `SET ROLE`; those belong in `bootstrap.sql`. Later contract (destructive) changes
ship only after no host runs the previous version.

The same `migrate` command then runs the Elsa and Quartz EF migrations through
`Migrations__WorkflowsConnectionString` (or `Workflows__ConnectionString` when unset) and grants
the Workflows runtime role (`Workflows__RuntimeRole`, default `egx_workflows`) DML on the
migrated objects. The migration connection needs to own the Elsa and Quartz schema objects and
be able to create them on the first deployment (including `CREATE` in `public` for Quartz's EF
history table). To run only the Elsa/Quartz step locally, use `migrate-workflows`.

Both workers use PostgreSQL advisory locks and share the Quartz cluster.
`Workflows:LockAcquisitionTimeoutSeconds` (default 10) bounds each wait for a Workflow Instance's
lock; the two-host tests set it to 1. Set `PLATFORM_HOSTS` to every peer API's private address
before starting each production host. Each API forwards
Release refresh to its own worker over the private Compose network and waits for confirmation.
The worker also checks the active Releases in PostgreSQL every 30 seconds.

## Deploying

```bash
EGX_HOSTS="h1=10.0.0.11:8080,10.0.0.11:8081 h2=10.0.0.12:8080,10.0.0.12:8081" \
EGX_LB_ADDRESS=10.0.0.5 scripts/deploy.sh
```

`EGX_HOSTS` lists each host with the addresses the load balancer reaches its API and Runtime
ports on. A remote checkout and its environment file must already be present on each host.
Use the same release tag on all hosts and run one rollout at a time. The rollout handles
unavailable hosts first so a retry can restore redundancy before touching a serving peer.
For every host in turn, `deploy/deploy-host.sh`:

1. **drains** it — confirms every affected backend has another healthy server, puts the
   target in maintenance, and waits for active sessions to finish;
2. **deploys** — pulls the configured images over SSH, then runs `docker compose up -d --wait`,
   which leaves an unchanged stack untouched;
3. **health-checks** — checks the API, worker and every enabled bundle for health;
4. **returns it to service** — sets the servers ready and waits until the load balancer's own
   checks pass.

A failure stops the rollout and the script keeps the target out of rotation. A drain timeout stops
before replacing containers. An unchanged host is drained and returned without a container being
replaced. The remaining environment (`EGX_SSH_USER`, `EGX_DIR`, `EGX_ENV_FILE`,
`EGX_LB_CONTAINER`, the timeouts) is documented at the top of `deploy/deploy-host.sh`.

## Proving it

```bash
scripts/two-host-smoke.sh
```

Builds the images and starts two isolated Compose projects and the load balancer on one
Docker engine. The proof exercises failover, recovery with one surviving host, both bundles,
asset availability across mixed Runtime versions, and a second deploy that replaces no
containers. CI runs it on every push to main and every pull request.

## Not here yet

- The TLS gateway with ModSecurity and the OWASP Core Rule Set (ADR-0046, issue #110).
- The static bundles supply entry pages and a link to the BFF sign-in. Studio builders and
  Runtime screens land through their own issues (#69, #101–#105 and the platform roadmap).
- PostgreSQL backups and point-in-time recovery are `deploy/postgres/` and
  `docs/runbooks/restore.md` (issue #228). High availability and failover with Patroni are in
  `docs/runbooks/failover.md` (issue #227); the Outage Notice runbook is issue #111.
- Production deploys run from EGX GitLab CI on EGX runners once the repository moves
  (ADR-0039, issue #112). GitHub CI exercises the scripts on a local engine. The SSH transport
  and infrastructure mounts still need an EGX deployment test.
