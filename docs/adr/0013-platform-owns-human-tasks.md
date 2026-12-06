---
status: accepted
---

# EGX Genesis owns Human Tasks; completion and Elsa resume commit in one narrow transaction

EGX Genesis, not Elsa, owns the Human Task: its state, Assignment, revision, Form Version and Votes. Elsa holds only a bookmark meaning "waiting for Human Task X". Claim, delegation, voting and the cross-application Task Inbox are platform domain, and this keeps the engine behind a small seam (start, resume with outcome, cancel).

Completing a Human Task commits **one narrow transaction** in the shared PostgreSQL database containing exactly: the Human Task moving to `Completed`, Elsa consuming the bookmark and recording the resume request, and the outbox message. Elsa runs the following Activities **after** commit, in the worker. External side effects (Run Data Operation against external systems, Notifications) never run inside that transaction, because they cannot be rolled back and would hold locks.

Clients never see or send Elsa bookmark ids; they act on Human Task ids and the server resolves the bookmark.

## Considered Options

- Elsa owns tasks: rejected, ties claim/delegation/voting/inbox to Elsa's model.
- Separate transactions with outbox and reconciliation: kept as the fallback.
- One wide transaction including the following Activities: rejected, external side effects inside a rollback-able transaction.

## Consequences

Phase 0 must prove that Elsa can enlist in an externally owned PostgreSQL transaction. If it cannot, fall back to separate commits with outbox, idempotent resume keyed on the Human Task id, a reconciliation job, and an Incident when resume keeps failing; users see the same "Completed, processing" state either way.

Elsa's own User Tasks module is not used and stays disabled; Human Tasks are platform-owned.

## Research

- [elsa-fit](../research/elsa-fit.md)
