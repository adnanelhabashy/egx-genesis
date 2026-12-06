---
status: accepted
---

# Retry by operation type; everything else becomes an Incident with audited operator actions

When a Workflow step fails against an external system:

- **Reads**, and writes the Creator marks **idempotent** (safe to repeat; the Reviewer checks the mark before Publish), retry automatically with exponential backoff up to a retry limit.
- **Non-idempotent writes are never retried automatically.** A failure or timeout raises an **Incident** immediately, marked "outcome uncertain".
- When automatic retries are exhausted, an Incident is raised.

The Incident view is available to the Admin and to an Application Role chosen per Application. It offers three actions, each requiring a reason and each audited:

- **Retry**: run the step again.
- **Cancel**: cancel the Workflow Instance.
- **Resolve manually**: after checking the external system, enter the step's actual result so the Workflow continues.

## Considered Options

- Retry everything automatically: risks duplicate external writes (e.g. registering a Disclosure twice).
- Never retry automatically: floods operators with Incidents from short network glitches.

## Consequences

Data Operations carry an idempotent flag. Incidents and their age are monitored and alerted on (v0.3 spec §19.2).
