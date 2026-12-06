---
status: accepted
---

# Notifications: in-app plus email through EGX's mail relay, links only

The MVP sends in-app notifications and email. Email leaves only through EGX's existing mail relay, the single approved outbound path, so EGX Genesis keeps no internet access of its own (ADR-0010). Emails carry no business content: a short localised message and a link that requires login (v0.3 spec §12.4). Delivery goes through the outbox with retries and deduplication; a failed email never repeats a completed workflow transaction.

"Links, not content" means a misdirected email cannot leak a Disclosure or other market-sensitive information before publication.

## Considered Options

- Adding SMS: deferred until EGX confirms an SMS gateway; it would be another Connector.
- In-app only: Partner Users would miss Returns and deadlines.
