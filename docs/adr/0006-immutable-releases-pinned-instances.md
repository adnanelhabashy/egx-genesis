---
status: proposed
---

# Immutable Releases with pinned Workflow Instances

Drafts are editable; published Versions and Releases are immutable. A Release is a manifest of exact Versions and is activated atomically. Each Workflow Instance pins its Release and dependencies at start and keeps running on them after newer Releases publish; Rollback only changes the default for new work. Old executable Versions are retained while any active instance depends on them. Automatic migration of running instances is out of scope; explicit, audited migration may come later. Source: spec §14.
