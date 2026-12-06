# Research: identity, authorization engines and org hierarchy

Resolves issue #6. Researched 2026-12-06 against primary sources (Keycloak docs and source, IETF/RFC Editor, Microsoft Learn, project repositories). Keycloak is already chosen (ADR-0014), so other identity providers (AD FS, Entra ID, Duende IdentityServer, OpenIddict) were **not** re-researched.

Legend: **[verified]** read in the cited primary source · **[unverified]** not confirmed in a primary source, check in Phase 0 · **[recommendation]** our reasoning, not a source claim.

## Summary

| Question | Answer |
|---|---|
| Keycloak license | Apache-2.0 [verified] |
| Keycloak support window | Security fixes go to the **current `major.minor` only**; 4 minor releases a year. Staying patched means upgrading roughly quarterly, or buying Red Hat build of Keycloak for LTS [verified] |
| HA | One Keycloak cluster with sessions in PostgreSQL fits ADR-0033 [verified] |
| AD department / manager | LDAP User Attribute mapper; `manager` is a DN and needs resolving [verified] |
| Partner MFA | OTP, WebAuthn, passkeys (supported 26.4), recovery codes (supported 26.3); no built-in SMS [verified / SMS unverified] |
| SSO across subdomains and custom domains | Works through top-level redirects to Keycloak; each domain has its own host-only BFF cookie [recommendation] |
| Browser login | RFC 10017 (Aug 2026, BCP 212): BFF is the recommended pattern. ASP.NET Core's built-in OIDC + cookie handlers are enough; Duende.BFF needs a paid production license [verified] |
| Personal API Tokens | Keycloak has none built in. Use **platform-issued opaque tokens, stored hashed**, validated by the API, with a Keycloak user-status check [recommendation] |
| Service Identities | Keycloak confidential client + client credentials grant; prefer key-based client auth over secrets [verified / recommendation] |
| Fine-grained authorization | Custom ASP.NET Core policy layer compiled to SQL predicates, on top of RLS (ADR-0005). OpenFGA/Casbin/Cedar/OPA don't fit record-list filtering or field masks well [recommendation] |

## 1. Keycloak licence, releases and operations

- **License:** Apache License 2.0 ([LICENSE.txt](https://github.com/keycloak/keycloak/blob/main/LICENSE.txt)). [verified]
- **Current version:** 26.8.2 ([downloads](https://www.keycloak.org/downloads)). [verified]
- **Cadence:** "4 minor releases every year, and a major release every 2-3 years". Breaking changes in a minor release must be opt-in ([release updates post, 2024](https://www.keycloak.org/2024/10/release-updates)). [verified, but the post is older than a year]
- **Security fixes:** "may be fixed in the current `major.minor` release"; lower-severity fixes go into the following `major.minor`. Users who can't upgrade regularly are pointed to Red Hat build of Keycloak for long-term support ([security policy](https://github.com/keycloak/keycloak/security/policy)). [verified] **Consequence:** with community Keycloak, EGX has to take a minor upgrade about every quarter. Budget for this or for an RHBK subscription; it's a stakeholder cost decision (spec §23.1).
- **HA topologies** ([HA guide](https://www.keycloak.org/high-availability/introduction)): [verified]
  - *Single cluster*: no external dependencies; can span low-latency zones; user sessions stored in the database. This matches ADR-0033 (one data centre, ≥2 nodes, PostgreSQL primary + standby).
  - *Multi-cluster v2*: supported from 26.8, no external Infinispan, but roughly doubles database CPU/write IOPS. *Multi-cluster v1* (`multi-site`) is deprecated. Not needed under ADR-0033.
  - Both need a **synchronously replicated database**. Patroni must run Keycloak's database with synchronous replication, or a failover can lose sessions and credentials. [verified requirement; Patroni configuration unverified]
  - User sessions are persisted to the database by default since 26.0 ([release notes](https://www.keycloak.org/docs/latest/release_notes/index.html)), so a node restart doesn't log users out. [verified]
- **Upgrades** ([update compatibility](https://www.keycloak.org/server/update-compatibility)): [verified]
  - Zero-downtime **patch** upgrades have been supported since 26.6 (release notes). Sticky sessions on the load balancer are recommended.
  - `kc.sh update-compatibility metadata` / `check` decides whether a rolling update is possible (exit code 0 = rolling, 3 = recreate). Treat **minor** upgrades as recreate (a short outage) unless `check` says otherwise. Plan them inside a maintenance window (and an Outage Notice if needed, ADR-0033).
  - Changing feature flags such as `persistent-user-sessions`, or database/cache settings, always forces a recreate.

## 2. AD/LDAP federation and manager/department attributes (ADR-0016)

From the [LDAP federation docs](https://github.com/keycloak/keycloak/blob/main/docs/documentation/server_admin/topics/user-federation/ldap.adoc): [verified]

- **Import mode ON** copies users into Keycloak's database. Passwords are never imported and are always validated against AD. **Edit mode READ_ONLY** blocks changes to mapped attributes, which matches "EGX Genesis never maintains its own copy" (ADR-0016).
- **Sync:** *Periodic full sync* and *periodic changed-users sync* ("creates or updates users created or updated after the last sync only"). Run a full sync first, then enable changed-users sync.
- **Mappers:** User Attribute, FullName, Hardcoded Attribute, Role, Hardcoded Role, Group, MSAD User Account, Certificate. The **User Attribute mapper** maps any LDAP attribute (e.g. `department`, `manager`) to a Keycloak user attribute.
- AD's `manager` attribute is a **single-valued DN** (`Object(DS-DN)`), with the back-link `directReports` on the manager's object ([AD schema](https://learn.microsoft.com/en-us/windows/win32/adschema/a-manager)). [verified]

Implications [recommendation]:

- Mapping `manager` gives a DN such as `CN=Ahmed X,OU=...`, not a username. Resolve it to the manager's Keycloak user, either by looking up the user whose LDAP DN matches (Keycloak stores `LDAP_ENTRY_DN` on imported users [unverified]) or with a small custom mapper. Decide this in Phase 0.
- "Requester's manager" resolves **at Human Task creation**, when the requester may not be logged in (ADR-0016). So the platform should read attributes from the **Keycloak Admin API** (service-account client with `view-users`), not from the current user's token. Token claims (via a User Attribute *protocol* mapper) are fine for the logged-in user's own department.
- **Freshness** equals the changed-users sync interval. Whether attributes also refresh on each login is **not stated** in the docs (single-user lookups are cached). [unverified] Data-quality checks also need a report of users with an empty or unresolvable `manager`, since ADR-0016 makes directory quality a routing dependency.

## 3. MFA for Partner Users (ADR-0027)

- **OTP** (TOTP/HOTP) and **WebAuthn** as a second factor; passwordless and loginless via passkeys ([WebAuthn docs](https://github.com/keycloak/keycloak/blob/main/docs/documentation/server_admin/topics/authentication/webauthn.adoc)). **Passkeys** supported since 26.4 ([release notes](https://www.keycloak.org/docs/latest/release_notes/index.html)). [verified]
- **Recovery codes** supported since 26.3, and the OTP required action can enforce recovery-code setup (26.4) ([Keycloak blog](https://www.keycloak.org/2025/10/recovery-codes)). Whether the `recovery-codes` feature is on by default is unclear. [partly unverified]
- **SMS/email OTP** as a second factor: not found among built-in authenticators; it would need a custom authenticator SPI. [unverified] SMS is also weak and needs an SMS gateway, so prefer TOTP + passkeys + recovery codes [recommendation].
- **Making MFA mandatory for Partner Users only** [recommendation]: a browser flow with a conditional sub-flow (e.g. *Condition – user role* or group membership) that requires OTP/WebAuthn, or a dedicated flow bound to External Application clients. Lost-device recovery for Partners is an operational process to agree with stakeholders.
- **Keycloak Organizations** (supported since 26.0; groups, invitations and shared IdPs added through 26.8) represents B2B partners inside a realm, with organization claims in tokens ([organizations docs](https://github.com/keycloak/keycloak/blob/main/docs/documentation/server_admin/topics/organizations/intro.adoc), release notes). [verified at overview level] **It's a strong candidate for modelling each Partner (Listed Company) and supplying the Partner id that ADR-0022 needs.** The exact claim format and whether a user can belong to more than one organization are [unverified]; check in Phase 0.

## 4. SSO across many subdomains and custom domains (ADR-0020)

[recommendation, built from the protocol behaviour in the sources above]

- Keycloak's SSO session cookie lives on **Keycloak's own host**. Each Application domain (`{slug}.<platform>` or a custom domain) runs its own OIDC authorization-code redirect through the BFF. Because these are **top-level redirects**, Keycloak sees its first-party cookie and returns immediately: the user logs in once. This doesn't depend on third-party cookies.
- Each domain gets **its own host-only BFF session cookie**. RFC 10017 recommends `Secure`, `HttpOnly`, `SameSite=Strict`, `Path=/`, **no `Domain` attribute**, and the `__Host-` prefix. It also warns that SameSite alone isn't enough when sites share an eTLD+1 (subdomain takeover), so add a custom-header CSRF check ([RFC 10017](https://www.rfc-editor.org/info/rfc10017)). [verified] This matches ADR-0020 and ADR-0025.
  - Caveat: with `SameSite=Strict`, the first top-level navigation from the platform-domain Task Inbox to `{slug}` won't send the cookie, causing an extra silent redirect. `Lax` may be the pragmatic choice; decide in the BFF slice.
- **Logout:** front-channel logout renders iframes for every app domain, and browsers increasingly block third-party cookies in iframes. Use **OIDC back-channel logout** to the BFF, which then needs a **server-side session store** (ASP.NET Core `ITicketStore`) indexed by Keycloak `sid`. [unverified that Keycloak documents this explicitly]
- **Client registration:** custom domains need their redirect URIs registered (ADR-0020 consequence). Options: one confidential client per Application, created through the Admin API when the Application or a domain is created (per-app audience, clean revocation), or a single client with many redirect URIs. Per-Application clients fit the application-scope invariant better.

## 5. BFF in ASP.NET Core (ADR-0025)

- **IETF guidance:** *OAuth 2.0 for Browser-Based Applications* is now **RFC 10017, BCP 212 (August 2026)** ([RFC Editor](https://www.rfc-editor.org/info/rfc10017), [datatracker](https://datatracker.ietf.org/doc/draft-ietf-oauth-browser-based-apps/)). It recommends the BFF pattern most strongly for business and personal-data applications: a confidential client using authorization code, with tokens kept on the server and proxy destinations restricted to an allowlist. Tokens held in the browser are the least secure option. [verified] **ADR-0025 is fully aligned.**
- **RFC 9700** (OAuth 2.0 Security BCP, Jan 2025) §2.4: "The resource owner password credentials grant … MUST NOT be used" ([RFC 9700](https://www.rfc-editor.org/rfc/rfc9700.html)). This confirms ADR-0031's rejection. [verified]
- **Microsoft guidance** ([Configure OIDC web authentication](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/configure-oidc-web-authentication), .NET 10–12): use a confidential client with code flow + PKCE; "Public OpenID Connect/OAuth clients are no longer recommended for web applications"; **PAR is used by default from .NET 9** if the server supports it (Keycloak does); recommends BFF. [verified]
- **Building blocks** [recommendation]: `AddCookie` + `AddOpenIdConnect` (`SaveTokens`, `MapInboundClaims = false`), an `ITicketStore` in PostgreSQL (small cookie, back-channel logout, server-side revocation), refresh-token renewal in a cookie `OnValidatePrincipal` event, a custom-header CSRF check, and YARP only if the BFF proxies to separate APIs. With a modular monolith (ADR-0001) the BFF and API may be the same process, which makes proxying unnecessary.
- **Duende.BFF:** "free for development, testing and personal projects, but production use requires a license" ([Duende BFF docs](https://docs.duendesoftware.com/bff/)). [verified] It isn't needed; everything above is in the box. This follows ADR-0011 (build, not buy).

## 6. Personal API Tokens (ADR-0031)

Keycloak has **no built-in personal access token / API key feature**. Searches found only community plugins and forum workarounds ([keycloak-web #741](https://github.com/keycloak/keycloak-web/issues/741), [forum](https://forum.keycloak.org/t/personal-access-token-pat/24318)). [verified absence in docs; no upstream feature request confirmed]

| Option | Fit with ADR-0031 |
|---|---|
| **Keycloak offline tokens** ([docs](https://github.com/keycloak/keycloak/blob/main/docs/documentation/server_admin/topics/sessions/offline.adoc)) | Poor. They're refresh tokens: the caller must run an OAuth refresh against Keycloak with a client id/secret. They survive logout, expire after 30 days idle by default (60-day max only if "Offline Session Max Limited" is on), and can't be scoped to specific Applications or steps natively. They aren't "stored only as hashes" by us, and ADR-0031's "last used" listing needs extra work. [verified facts] |
| **Token exchange (standard V2)** ([docs](https://www.keycloak.org/securing-apps/token-exchange)) | Doesn't apply. It's supported since 26.2 but covers only internal-to-internal exchange between clients; impersonation is "Not implemented yet" in V2. [verified] |
| **Platform-issued opaque tokens, stored hashed** | **Recommended.** Random secret with a prefix (e.g. `egxg_pat_…`), SHA-256 hash stored with owner, Application/step scope, expiry, `last_used_at`; shown once. The API authenticates it as its own scheme and builds a principal for the owner. Matches ADR-0031 word for word. [recommendation] |

Requirements for the recommended option [recommendation]:

- **"Disabling the person in Keycloak invalidates all their tokens at once" (ADR-0031)** doesn't come for free. On each use, the API must check that the owner is still enabled (Keycloak Admin API, cached for a short TTL such as 60s), and/or consume Keycloak **admin events** to revoke at once (needs an event-listener SPI or polling). Also re-check that the owner still holds the Application Role, so a token never outlives its permissions.
- Creation must require a **recent MFA login** (check the `acr`/`amr` claims or `auth_time` on the BFF session). This keeps the MFA guarantee of ADR-0027.
- Hash comparison in constant time; rate-limit failed lookups at the Endpoint gateway; never log the token.
- **ADR-0014 tension:** ADR-0014 says *all* users and service identities authenticate through Keycloak. With platform tokens, the person authenticates to Keycloak only when *creating* the token, and the API validates each call itself. Record this as an amendment or clarification of ADR-0014.

## 7. Service Identities (ADR-0032)

- Keycloak's **client credentials** grant is for clients acting "on behalf of themselves", e.g. background services ([OIDC layers](https://www.keycloak.org/securing-apps/oidc-layers)). Clients authenticate "with a secret or with public/private keys". The X.509 docs prefer "Service accounts together with the MTLS client authentication" over direct grants. The client credentials grant doesn't issue offline tokens (offline docs). [verified]
- [recommendation] One confidential client per Service Identity with *Service accounts* enabled; give it Application-scoped roles, not realm admin roles. Prefer **signed-JWT client auth (`private_key_jwt`) or mTLS** over shared secrets; keep keys in the secrets store (Secret Reference). The platform should reject any Service Identity principal on Step Endpoints (ADR-0030/0032) by checking the token's `client_id` / service-account flag, backed by a negative test.

## 8. Fine-grained authorization: app, record, field and Partner scoping

What has to be enforced: Application scope (ADR-0005), Application Roles per Application (ADR-0016), record-level and Partner Owner scoping with 404 (ADR-0022), field-level read/write permissions, and Admin-has-no-data-by-default (ADR-0015). Most of these are **list filters over Grids and Endpoints**, not yes/no checks.

| Engine | License / status | Record lists | Field-level | Fit |
|---|---|---|---|---|
| **Custom ASP.NET Core policy layer** (resource-based `IAuthorizationHandler` + query filters) | MIT (part of .NET) | Compile rules to SQL `WHERE` predicates; RLS already stops cross-app leaks | Field masks from Data Model metadata | **Recommended** [recommendation] |
| **OpenFGA** (ReBAC, Zanzibar-style) | Apache-2.0; CNCF **Incubating** since 2025-10-28; PostgreSQL 14+ backend; official .NET SDK `OpenFga.Sdk` ([repo](https://github.com/openfga/openfga), [CNCF](https://www.cncf.io/projects/openfga/)) [verified] | `ListObjects` defaults to max **1000 results / 3 s** and is meant for "small object collections"; for large lists the docs say "filter and sort on your database, then call `/batch-check`" ([docs](https://openfga.dev/docs/interacting/relationship-queries)) [verified] | Not modelled natively | Extra service + dual-write of tuples; poor for paged Grids |
| **OPA** (Rego) | Apache-2.0; CNCF **Graduated** ([docs](https://www.openpolicyagent.org/docs)) [verified] | Partial evaluation can "derive the needed SQL filter at run time" ([filtering](https://www.openpolicyagent.org/docs/filtering)) [verified] | Possible in Rego | A Go server/sidecar plus Rego for two developers; .NET translation layer needed [recommendation] |
| **Casbin.NET** | Apache-2.0; ACL/RBAC/ABAC with domains ([repo](https://github.com/casbin/Casbin.NET)) [verified] | Only `Enforce(sub, obj, act)` shown; no list filtering found [verified absence on README] | Not native | Thin gain over custom code |
| **Cedar** | Apache-2.0; Rust crate + Wasm/JS bindings only ([repo](https://github.com/cedar-policy/cedar)) [verified] | Partial evaluation status not confirmed [unverified] | Possible | No .NET binding: needs FFI or a sidecar. Reject for now |

Reasoning [recommendation]:

- Permissions in EGX Genesis are **metadata the platform already owns** (Application Roles, Partner Owner field, per-field permissions in the Data Model, Release-pinned). A custom layer evaluates them in-process against the same Release, keeps a single database (ADR-0004), and turns rules into SQL so paging and sorting stay correct. An external engine would need syncing on every Publish and would still need a SQL translation for Grids.
- Keep it **deny-by-default and centralised**: one `IRecordAccessPolicy` that every Record Store / Endpoint / Grid query passes through, with Partner scoping applied unconditionally (ADR-0022), and the negative tests AGENTS.md requires.
- **Revisit OpenFGA** if relationship-style sharing appears (e.g. "share this record with user X", delegation chains). Keycloak Authorization Services (UMA) was not evaluated. [unverified]

## 9. Org hierarchy source

ADR-0016 already chose AD via Keycloak. That works with the mappers above (§2). An HR-system feed or a platform-owned directory would contradict ADR-0016, so they weren't pursued. Open points for stakeholders: who keeps AD `manager`/`department` accurate, and the agreed sync interval.

## Risks to accepted ADRs

- **ADR-0031 (Personal API Tokens):** "Disabling the person in Keycloak invalidates all their tokens at once" isn't provided by Keycloak. It needs a per-call status check or an admin-event listener (§6).
- **ADR-0014 (Keycloak for all authentication):** platform-issued PATs mean Endpoint calls with PATs aren't authenticated by Keycloak at call time. Needs an explicit amendment (§6).
- **ADR-0033 (single-site HA):** Keycloak needs a **synchronously** replicated database, and minor upgrades are recreate (downtime) operations on a quarterly cadence (§1). Not a contradiction, but an ops and cost item, including the community vs RHBK decision.
- No contradiction found with ADR-0020, ADR-0022, ADR-0025, ADR-0027 or ADR-0032.

## Not checked

- The current Keycloak docs on back-channel logout and third-party cookies; Keycloak Organizations claim format and multi-membership; SMS OTP options; Cedar partial evaluation; Keycloak Authorization Services. Exact versions and licenses still need pinning in Phase 0 (spec §18.2).
