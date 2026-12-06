---
status: accepted
---

# Immutable Releases with fully pinned Workflow Instances

Drafts are editable; published Versions and Releases are immutable. A Release is a manifest of exact Versions and is activated atomically. When a Workflow Instance starts, it pins its Release and every dependency (Workflow, Forms, Rules, Data Model Versions) and keeps them until it finishes, even after newer Releases publish. Rollback only changes which Release new work uses. Old Versions are retained while any running instance depends on them.

Full pinning keeps behaviour predictable and gives auditors a clean story: every request ran under exactly one known set of Versions.

## Considered Options

- Pin only the Workflow graph and late-bind Forms and Rules per Human Task: bug fixes reach running instances, but requests mix Versions and old step data may not fit new Forms.
- Full pinning plus an explicit "compatible patch" applied to selected running instances: the right long-term fix, deferred as a Future capability (a form of instance migration).

## Consequences

A defect fixed in a new Release does not reach running instances. In the MVP an Admin handles them with a bulk action: list instances by Release and step, then cancel and restart or handle by hand, all audited.
