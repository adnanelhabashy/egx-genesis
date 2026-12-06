---
status: accepted
---

# Self-hosted and offline-capable, no mandatory SaaS

EGX Genesis runs entirely inside EGX infrastructure, including restricted networks. No mandatory internet connection or third-party cloud service at runtime: frontend assets, fonts and Form.io assets are bundled locally, packages and images come from internal mirrors, and outbound HTTP is allowlisted. This rules out hosted form, workflow or identity SaaS and favors components with self-hostable, permissive licenses (verified per pinned version in Phase 0). Source: v0.3 spec §2.1, §19.1.

Partners reach only the Endpoint gateway over EGX's private links (ADR-0019); production has no outbound internet dependency; only External Applications' Runtime is reachable from the internet (ADR-0027).
