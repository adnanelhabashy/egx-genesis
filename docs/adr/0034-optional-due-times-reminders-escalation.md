---
status: accepted
---

# Due times, reminders and escalation are optional per Human Task step, in the MVP

Each Human Task step can optionally be configured by the Creator with:

- a **Due Time** (fixed duration or a date from Workflow data), shown in the Task Inbox with an overdue badge;
- **Reminders** by email and in-app, before and/or after the Due Time, with configurable offsets;
- **Escalation** after a configurable overdue period: a chosen Application Role is notified and may reassign the task (explicit and audited, ADR-0016).

All three are off unless the Creator enables them, and every value is configurable per step. They are built on Elsa's Timer and Delay Activities plus platform Notifications, so the cost is small; they protect legal deadlines such as Disclosure deadlines.

## Consequences

Timers and SLA escalation move from Future to MVP. Whether Disclosures carry a regulatory deadline the platform should display (e.g. "within 24 hours of the event") is still unknown and is an open fact (architecture spec §11).

## Amendment (2026-12-11)

Reminders and escalation use the platform's own `workflows.human_task_timers` table and worker, not Elsa Timer or Delay. They notify or reassign only; they never advance a Workflow, because Elsa alone advances Workflows (ADR-0002).
