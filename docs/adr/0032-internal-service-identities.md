---
status: accepted
---

# Service identities exist for internal systems only and never act on Human Tasks

The Admin can create Service Identities in Keycloak for EGX internal systems and for calls between Applications (ADR-0012), e.g. a background HR Workflow calling an IT Endpoint at 03:00, or the EGX website reading accepted Disclosures. A Service Identity may call ordinary Endpoints it is granted. It can never perform a Human Task action (Step Endpoints are person-only, ADR-0030) and is never issued to Partners. Its calls are audited under the service's name.

Background Workflows and internal integrations have no person behind them; borrowing the identity of whoever started the Workflow would misrepresent who acted in the audit.

## Considered Options

- No service identities, every call as a person: fragile (the starter may have left) and falsifies the audit.

## Amendment (2026-12-11)

A Service Identity is bound to exactly one Partner, or holds an explicit, audited `cross_partner` grant on its `service_grants` row. With neither, every Partner-scoped policy denies. A cross-Partner call writes `partner.cross_access`. "Never issued to Partners" means a Partner cannot hold or create a Service Identity; it does not mean an internal service cannot act for a Partner.
