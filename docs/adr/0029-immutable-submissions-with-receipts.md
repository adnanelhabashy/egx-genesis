---
status: accepted
---

# Regulatory submissions are immutable, numbered, server-timestamped and receipted

When a Workflow step is marked as a **submission point** (e.g. the Company Approver sending a Disclosure to EGX), the platform freezes a numbered Form Submission: the Form data snapshot plus a SHA-256 hash of each Attachment. It is stamped with the server's UTC time from an NTP-synchronised clock, never the browser's. The submitter immediately receives a **Submission Receipt**: reference number, Submission number, timestamp and content hash.

A Return makes the submitter work on a new Submission; earlier Submissions are never modified and stay visible to reviewers and auditors.

This is a platform capability reusable by any regulatory Application, not Disclosure-specific code. It lets EGX prove what was sent and when, and gives the Partner proof of timely submission.

## Considered Options

- One editable record with an audit log: reconstructing exactly what was sent at a given moment from change logs is fragile and weak in a dispute.

## Consequences

Server clocks must be monitored for drift. Submission Receipts and their hashes are also written to the tamper-evident audit (ADR-0023).
