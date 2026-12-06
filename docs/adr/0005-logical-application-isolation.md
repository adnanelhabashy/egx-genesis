---
status: proposed
---

# Logical Application isolation in a shared database

Applications share one database and runtime, isolated logically: every app-owned row carries `application_id`, scope is enforced at API, service and repository layers, scoped foreign keys prevent cross-app references, and cross-app access requires an explicit grant. PostgreSQL row-level security is considered as defense in depth. Database- or infrastructure-per-Application was rejected for internal EGX use; it remains the path if unrelated organizations or stricter regulatory separation are ever required (spec §23.1 open decision). Source: spec §13.2.
