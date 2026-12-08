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
