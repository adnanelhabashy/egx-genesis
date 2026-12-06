---
status: accepted
---

# Each Partner manages its own users through a Partner Administrator, with a 90-day access review

The Admin creates each Partner and its first Partner Administrator, an officially nominated person. A Partner Administrator invites and removes their own Partner's users and grants them that Partner's Application Roles (e.g. Preparer, Company Approver) in External Applications, and nothing else: never EGX roles, other Partners or design-time roles. Every change is audited. The Partner is responsible for removing leavers; the Admin can disable any account at any time.

Every 90 days each Partner Administrator must confirm their user list; unconfirmed accounts are suspended.

The people who know when someone joins or leaves a company are the ones who manage its users, which scales to hundreds of Listed Companies. This is a runtime Partner role, not a fourth design-time role (ADR-0015 unchanged).

## Considered Options

- Admin manages all Partner Users: slow, and EGX cannot know who has left a company.
- Self-registration approved by EGX: easy to abuse, and approval becomes a bottleneck.
