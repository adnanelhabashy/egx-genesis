---
status: proposed
---

# Modular .NET backend with a separate worker, not microservices

The platform starts as one modular .NET backend plus a separate background worker process, rather than a service per module. Internal module boundaries (workflow, tasks, integrations, notifications, queries, Dynamic API) are kept explicit so hot spots can be split out and scaled later once measured. A two-developer team cannot afford microservice operations on-prem before the core is proven. Source: spec §4.3.
