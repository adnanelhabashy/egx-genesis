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
re-created by the login tests over the Admin REST API):

- `department` and `manager` flow AD-style into the BFF session as ID-token claims via client
  protocol mappers (`oidc-usermodel-attribute-mapper`, `id.token.claim=true`). The manager claim
  is the AD distinguished name (`CN=Ahmed Mahmoud,OU=…`); the BFF displays its common name.
  Resolving the DN to the manager's Keycloak **user** (needed when the requester is not the
  logged-in user, e.g. "requester's manager" at Human Task creation) is still open for the
  Human Task tickets; it needs the Admin API with `view-users`, not token claims.
- **Freshness = the next login.** Token claims are minted when the user authenticates; an
  established BFF session keeps the claims it was built with until the user logs in again
  (covered by `Directory_changes_show_up_at_the_next_login_but_not_in_a_live_session`). In
  production the bound is the AD→Keycloak sync interval (periodic changed-users sync), not the
  login; both numbers belong in the Keycloak/AD federation rollout.
- Keycloak 26.8 operational findings: the user-profile API must allow unmanaged attributes
  (`unmanagedAttributePolicy: ADMIN_EDIT`) for directory attributes to be writable through the
  Admin REST API — in production the LDAP federation writes them and is unaffected; the Admin
  REST **search** endpoint omits `attributes` (read the user resource by id); a partial user
  PUT clears unset profile fields and triggers a `VERIFY_PROFILE` required action at the next
  login (write the full representation back).
- Still to verify with real AD (stakeholder sign-off, architecture spec §11): the LDAP User
  Attribute mapper config, the DN→user resolution strategy, and the agreed sync interval.

