---
status: accepted
---

# Out-of-office delegation, limited to holders of the same Application Role

A person may set a delegate and a date range. During that range, new Human Tasks assigned to them by name go to the delegate, but only if the delegate already holds the same Application Role. Permissions (ADR-0047) and the distinct-actor rule are evaluated against the delegate, so delegation can never grant access the delegate does not already have, nor let one person both prepare and approve the same item. Partner Users may delegate only within their own Partner. Every delegation and every delegated action is audited as "done by X on behalf of Y".

Task Queues and Escalation (ADR-0034) still cover team absence; delegation covers named assignments such as "requester's manager".

## Considered Options

- No delegation in the MVP, relying on Task Queues, Escalation and audited reassignment: rejected by the owner.
- Free delegation to anyone: a back door around permissions.

## Consequences

Tasks already assigned before the delegation starts stay with the original assignee unless explicitly reassigned (ADR-0016).

## Amendment (2026-12-11)

For the Distinct-Actor Rule a delegated step counts for both the delegate and the delegator: the excluded-actor set of later steps contains both. Delegation narrows the possible actors; it never lets one person act twice on the same Disclosure.
