---
status: accepted
---

# Cancelling a Workflow Instance cascades to its tasks and timers

An Admin can cancel a running Workflow Instance (ADR-0006). Cancellation is one platform action, not a Workflow edge.

## Decision

- The instance state becomes `Cancelled`; the start row is closed with the reason and the actor.
- Every open Human Task of that instance becomes `Cancelled`; timers, reminders and escalations stop; notifications not yet sent are dropped from the outbox.
- One `human_task_events` row per task and one `workflow.instance.cancelled` audit row record the reason. Cancelling an already finished instance reports `already_finished` and continues the batch.
- Withdrawal by the requester is allowed only before the first Submission Point (#80). After it, only a Return can change the path.
- Elsa never advances a cancelled instance; a late resume request for it is acknowledged and discarded.

## Consequences

Jobs must filter `Cancelled` instances and tasks. Retention keeps cancelled rows until their period ends (#191). The Admin list shows who cancelled and why. `workflow_starts` keeps the reserved start id so a retry cannot start a new instance by accident.

## Proven by

#73 (cascade and withdraw rules) and #74 (bulk cancel by Release and step).
