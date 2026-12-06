---
status: accepted
---

# People facts come from the directory; Application Roles live in each Application

Identity, department and manager come from EGX's Active Directory through Keycloak; EGX Genesis reads them and never maintains its own copy of the hierarchy. Application Roles (e.g. "Procurement Approver") are defined inside each Application, and the Admin assigns them to Keycloak groups or individual users (Partner Administrators assign their own Partner's roles, ADR-0041). Keeping managers in two places would drift, while Application Roles are business-specific and change with each Application.

Assignment rules such as "requester's manager" resolve **when the Human Task is created**, and the result is stored on the task. A later change in the directory does not move existing tasks; reassigning them is an explicit, audited action.

## Consequences

Directory quality (accurate manager and department attributes in AD) becomes a dependency of routing. How Keycloak exposes these attributes, and how fresh they are, is verified with the Keycloak and AD federation work in Phase 1.
