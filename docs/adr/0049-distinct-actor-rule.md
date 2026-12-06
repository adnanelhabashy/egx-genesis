---
status: accepted
---

# The Distinct-Actor Rule is a per-step platform setting, enforced by the server on every path

A Creator can mark a Human Task step "must not be done by the person who acted on step X" (one or more earlier steps of the same Workflow Instance). Example: EGX Examiner L2 must not be the person who acted as Examiner L1 on that Disclosure.

`Workflows` checks the rule on the server when a person claims or completes the task, on every path: Form, Step Endpoint (ADR-0030) and Delegation (ADR-0048, where it is evaluated against the delegate). A Task Queue hides the task from a person the rule excludes. An excluded person who tries anyway gets a refusal that is audited. If the rule leaves nobody eligible, the task is escalated (ADR-0034) instead of being blocked silently.

This is a runtime check on business actions. It is unrelated to Publishing, which has no four-eyes rule (ADR-0015).

## Considered Options

- Hard-coding the check in each Workflow with an Elsa expression: every Application must remember it, and the UI, Step Endpoints and Delegation would each need their own copy.
