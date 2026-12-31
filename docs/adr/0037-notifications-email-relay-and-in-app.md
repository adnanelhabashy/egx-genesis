---
status: accepted
---

# Notifications: in-app plus email through EGX's mail relay, links only

The MVP sends in-app notifications and email. Email leaves only through EGX's existing mail relay, the single approved outbound path, so EGX Genesis keeps no internet access of its own (ADR-0010). Emails carry no business content: a short localised message and a link that requires login (v0.3 spec §12.4). Delivery goes through the outbox with retries and deduplication; a failed email never repeats a completed workflow transaction.

"Links, not content" means a misdirected email cannot leak a Disclosure or other market-sensitive information before publication.

ADR-0061 records one narrow exception to the "requires login" rule: an Email Approval link for a named approver with TOTP enrolled is verified by TOTP on its own confirmation page instead of interactive login. Delivery stays link-only with no business content, and the exception covers only that single approval action.

## Considered Options

- Adding SMS: deferred until EGX confirms an SMS gateway; it would be another Connector.
- In-app only: Partner Users would miss Returns and deadlines.
