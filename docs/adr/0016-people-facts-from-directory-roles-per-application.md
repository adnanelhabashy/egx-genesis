---
status: accepted
---

# People facts come from the directory; Application Roles live in each Application

Identity, department and manager come from EGX's Active Directory through Keycloak; EGX Genesis reads them and never maintains its own copy of the hierarchy. Application Roles (e.g. "Procurement Approver") are defined inside each Application, and the Admin assigns them to Keycloak groups or individual users (Partner Administrators assign their own Partner's roles, ADR-0041). Keeping managers in two places would drift, while Application Roles are business-specific and change with each Application.

Assignment rules such as "requester's manager" resolve **when the Human Task is created**, and the result is stored on the task. A later change in the directory does not move existing tasks; reassigning them is an explicit, audited action.

## Consequences
Directory quality (accurate manager and department attributes in AD) becomes a dependency of routing. How Keycloak exposes these attributes, and how fresh they are, is verified with the Keycloak and AD federation work in Phase 1.

## Phase 1 result: attribute plumbing and freshness (issue #57)

Verified against real Keycloak 26.8 (dev realm in `docker/keycloak/egx-genesis-realm.json`,
imported under a disposable name by the login tests):

- `department` and `manager` flow AD-style into the BFF session as ID-token claims via client
  protocol mappers (`oidc-usermodel-attribute-mapper`, `id.token.claim=true`). The manager claim
  is the AD distinguished name (`CN=Ahmed Mahmoud,OU=…`); the BFF displays its common name.
  Resolving the DN to the manager's Keycloak **user** (needed when the requester is not the
  logged-in user, e.g. "requester's manager" at Human Task creation) is still open for the
  Human Task tickets; it needs the Admin API with `view-users`, not token claims.
- **Freshness requires both a directory update in Keycloak and a new BFF session.**
  A newly issued ID token reflects the facts then visible to Keycloak. A live BFF session
  keeps its snapshot until a new login and expires after eight hours without sliding.
  The AD-to-Keycloak sync interval and cache policy determine when a new login can see a change.
- Keycloak 26.8 operational findings: the user-profile API must allow unmanaged attributes
  (`unmanagedAttributePolicy: ADMIN_EDIT`) for directory attributes to be writable through the
  Admin REST API — in production the LDAP federation writes them and is unaffected; the Admin
  REST **search** endpoint omits `attributes` (read the user resource by id); a partial user
  PUT clears unset profile fields and triggers a `VERIFY_PROFILE` required action at the next
  login (write the full representation back).
- The integration tests use Keycloak user attributes as substitute directory data. EGX
  must verify the bind, mapper output, cache settings and synchronization interval against
  its directory.

### Keycloak federation settings

1. In the deployment realm, add an LDAP User Federation provider with vendor **Active
   Directory** and edit mode **READ_ONLY**. Use EGX’s trust chain, encrypted LDAP connection,
   Users DN and a read-only bind identity managed through EGX’s secret provider.
2. Add two **User Attribute** LDAP mappers. Map AD `department` to Keycloak `department`
   and AD `manager` to Keycloak `manager`. Set both mappers read-only and keep the
   attributes unavailable for self-service edits in the realm’s User Profile settings.
3. Configure Full Sync and agree a Changed Users Sync interval and a user-cache policy with
   the directory owner. Keep the `department` and `manager` user-attribute protocol mappers
   on the confidential BFF client and include both claims in its ID token.
4. Validate a directory account on two Application hosts. Change its department or manager
   in AD, observe the updated Keycloak account after synchronization, then start a new BFF
   session and confirm the new value. Check that the existing session keeps its snapshot.

[Keycloak LDAP and Active Directory guide](https://www.keycloak.org/docs/26.8.0/server_admin/#_ldap)

## Phase 2 result: resolving "the requester's manager" (issue #166)

The Human Task Activity resolves the raw AD `manager` claim (the distinguished name, kept on
the Workflow Instance as `RequesterManagerDn` next to `RequesterId`) **when the task is
created**, through a Keycloak Admin API service account, and stores the resolved user id on
the task. A later directory change therefore never moves an existing task; reassigning one
stays the explicit, audited `ReassignTask` action.

- **Service account.** Client `egx-directory` in the Application's realm, confidential with
  service accounts enabled. Its only role is the `realm-management` client role
  `view-users`; its secret is the Secret Reference `directory-client-secret` (never a value
  in a definition, bundle or log). `Directory:KeycloakAdminUrl` and `Directory:Realm` locate
  the realm; the lookup reads only the user endpoints.
- **Keycloak 26.8.2 audience check.** The Admin API accepts a service-account token only if
  the client carries the built-in `kc-admin-api` client scope (the upgrade grants it to
  `admin-cli` and the console, not to custom clients). The directory client must be
  provisioned with it as a default client scope; without it every admin call answers 401.
- **User search.** Keycloak 26's `q=` parameter searches user **attributes**, so in a realm
  whose users carry the `manager` attribute it matches all of them. The CN lookup uses
  `search=` (username, first/last name, email), which is a substring match; it fetches up to
  ten candidates and keeps only those whose full `firstName lastName` or username equals the
  CN exactly (ordinal, case-insensitive, trimmed). Exactly one such match resolves the DN;
  zero or several do not, so a CN like "Ali" can never resolve to "Alice Ahmed".
- **Unresolved is visible.** No DN, an unknown DN, a manager without Membership, a manager
  equal to the requester, or an unreachable directory (connection refused, timeout, 5xx)
  never assigns the task to the requester. With an Escalation Role the task starts
  `Escalated` in that Application Role's queue with no assignee and an `assignment_unresolved`
  history event; without one the Activity faults and #95 surfaces the Incident.
- **An outage is logged.** When the directory call throws, the Activity logs a warning with
  the CN only — never the rest of the DN, never the client secret — so operators see the
  outage instead of only its escalated tasks.

**Decision (issue #166):** department-manager and directory-group assignment are **not** in
the MVP. The requester's manager plus Task Queues cover assignment routing; adding either
rule later is another resolver on the same stored-Assignment columns.
