---
status: accepted
---

# Archiving an Application makes it read-only for good

An Application that is no longer used is **archived**. It is not deleted; deletion would destroy Business Records, audit links and the meaning of pinned Releases.

## Decision

- Archiving is an Admin action with a reason, audited as `application.archived`.
- An archived Application: no new Workflow starts, no new Endpoints calls (410 `application_archived`), no Draft edits, no Publish.
- Running Workflow Instances finish normally. Open Human Tasks can still be completed.
- Readers keep working: Grids, records, history and Reports answer for members with a role, read-only.
- The slug and every custom domain stay reserved forever; creating a new Application with that slug is refused.
- Restore is not offered. A new Application starts with a new slug.
- Rollback and export still work from the archived Release manifest; packages can be imported elsewhere.

## Consequences

One `archived_at`, `archived_by`, `archive_reason` state on the Application. Every start, Endpoint dispatch, Draft save and Publish checks it server-side. The Admin screen shows the state and hides actions. Backup and retention keep archived data under the agreed periods.

## Proven by

#221 adds the state columns; #188 builds the guards, the Admin button and the tests.
