---
status: accepted
---

# The Distinct-Actor Rule is a per-step platform setting, enforced by the server on every path

A Creator can mark a Human Task step "must not be done by the person who acted on step X" (one or more earlier steps of the same Workflow Instance). Example: EGX Examiner L2 must not be the person who acted as Examiner L1 on that Disclosure.

`Workflows` checks the rule on the server when a person claims or completes the task, on every path: Form, Step Endpoint (ADR-0030) and Delegation (ADR-0048, where it is evaluated against the delegate). A Task Queue hides the task from a person the rule excludes. An excluded person who tries anyway gets a refusal that is audited. If the rule leaves nobody eligible, the task is escalated (ADR-0034) instead of being blocked silently.

This is a runtime check on business actions. It is unrelated to Publishing, which has no four-eyes rule (ADR-0015).

## Considered Options

- Hard-coding the check in each Workflow with an Elsa expression: every Application must remember it, and the UI, Step Endpoints and Delegation would each need their own copy.

## Implementation (issue #68)

- `HumanTaskActivity` carries `DistinctFrom` — comma- or semicolon-separated Elsa Activity ids of earlier Human Task steps in the same Workflow Instance — and `EscalationRole`.
- The rule resolves at task creation, following ADR-0016's resolve-at-creation rule: `Workflows` reads the Completed tasks of those earlier steps and snapshots their `completed_by` actors in `human_tasks.excluded_actor_ids`. Any outcome counts, because the person did act.
- `IWorkflows.ClaimTask` and `CompleteTask` carry the exclusion in the same SQL predicate as the state change, so Form, Step Endpoint and Delegation callers share one check. A refusal returns `Excluded`, appends a `refused` Human Task event, and the BFF audit records `human_task.claim_refused` or `human_task.completion_refused` with `reason = distinct_actor`.
- The Task Inbox and the cross-Application `task_inbox` RLS policy hide the task from an excluded actor.
- When no named assignee, or no known holder of the target Application Role, remains eligible, the task starts `Escalated` instead of `Pending`/`Queued`. If eligibility shrinks after creation (a holder loses Membership or the role), the excluded holder's claim re-evaluates it and escalates then. Its `escalation_role` sees it in the Inbox and reassigns it through the explicit, audited path; escalation never acts on the task itself. The Activity and the module require an escalation role whenever the rule is configured, and reassignment refuses an excluded user or a role whose only known holders are excluded, so a stranded task is never silent.
- Directory group grants cannot be resolved inside the platform. A queue with a group grant counts as possibly eligible at creation, and exclusion is enforced when a member tries to claim. A group whose every member is excluded therefore does not auto-escalate at creation; the general overdue escalation work (#83) covers that path.
