---
status: accepted
---

# EGX Genesis owns Human Tasks and resumes Workflows through an outbox

EGX Genesis, not Elsa, owns the Human Task: its state, Assignment, revision, Form Version and Votes. Elsa holds only a bookmark meaning "waiting for Human Task X". Claim, delegation, voting and the cross-application Task Inbox are platform domain, and this keeps the engine behind a small seam (start, resume with outcome, cancel).

Completing a Human Task commits the task's `Completed` state and its resume request in **one PostgreSQL transaction**. The worker delivers the request after commit. Elsa consumes the bookmark and runs the following Activities in the worker. External side effects such as Run Data Operation and Notifications are outside the Human Task completion transaction.

Clients never see or send Elsa bookmark ids; they act on Human Task ids and the server resolves the bookmark.

## Considered Options

- Elsa owns tasks: rejected, ties claim/delegation/voting/inbox to Elsa's model.
- Separate transactions with outbox and reconciliation: selected after the Phase 0 spike.
- A shared transaction for completion, bookmark consumption and the outbox: Elsa could enlist but its direct resume API ran following Activities inline.
- One wide transaction including the following Activities: rejected, external side effects inside a rollback-able transaction.

## Consequences

Resume is idempotent and keyed on the Human Task id within its Application. A reconciliation job recovers pending requests and raises an Incident when resume keeps failing. Users see "Completed, processing" while the request is pending.

Elsa's own User Tasks module is not used and stays disabled; Human Tasks are platform-owned.

## Phase 0 P1 result

The spike uses Elsa 3.7.1, its EF Core PostgreSQL provider, and Npgsql 10.0.3. The results were verified on PostgreSQL 18.1, and CI runs the same tests against the harness's PostgreSQL 19 image. Elsa 3.7.1 avoids the `JsonSchema.Net` dependency excluded by ADR-0050. This is the P1 test pin. [Issue #43](https://github.com/adnanelhabashy/egx-genesis/issues/43)

| Elsa API | Observed behavior |
| --- | --- |
| `IWorkflowResumer.ResumeAsync` | The Human Task, outbox row and bookmark consumption committed or rolled back together in a Read Committed `TransactionScope`. The platform and Elsa used the same connection string and opened connections sequentially, with no distributed transaction. The following Activity ran inside the scope and still read `Pending` from an independent connection. |
| `IWorkflowDispatcher.DispatchAsync(DispatchResumeWorkflowsRequest)` | Dispatch returned without waiting for the following Activity. The background Activity observed the Human Task as `Pending` before the caller rolled back. Elsa then persisted the resume independently. |
| `IBookmarkQueue.EnqueueAsync` | The durable resume request enlisted with the Human Task and outbox. The bookmark remained present through commit and while the worker ran the following Activity. The worker consumed the bookmark when it persisted the resumed Workflow Instance. |

The fallback commits the Human Task and a pending resume request in the same platform transaction. The outbox key is `(application_id, human_task_id)` and a duplicate completion preserves the original outcome. The worker reads committed outbox rows and resumes the matching Elsa bookmark. Reconciliation resumed an undispatched request, acknowledged a resume whose acknowledgement was lost without repeating the Activity, and flagged an Incident after three unresolved attempts when a bookmark was missing or Elsa repeatedly timed out trying to acquire its resume lock.

The spike used one Application, a single worker and a Workflow that finishes immediately after one Human Task. The lost-acknowledgement test redelivers after Elsa has persisted the resume. A worker failure before that commit can replay the following Activity, so its external effects need their own idempotency under ADR-0040. For longer Workflows, reconciliation needs durable evidence of the specific Human Task's resume.

## Research

- [elsa-fit](../research/elsa-fit.md)
