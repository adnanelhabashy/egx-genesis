---
status: accepted
---

# Three design-time roles; separation of duties by role, not by person

Building and publishing Applications uses three roles: **Creator** (edits Drafts, cannot Publish), **Reviewer** (reviews Drafts, then Publishes or returns them) and **Admin** (everything, including Publishing their own changes). Creator and Reviewer are granted per Application; Admin is the only platform-wide role and also covers the spec's Application Administrator and Integration Administrator. Control comes from role assignment only. There is no per-person four-eyes check: someone holding both Creator and Reviewer, or Admin, can publish their own work.

## Admin and business data

Admin power covers building, publishing and administration, not Business Records. By default an Admin sees no Business Records; to see data in an Application, the Admin grants themselves an Application Role like anyone else, and every such grant is audited. This keeps a trail of every privileged look at sensitive data (salaries, complaints, investigations) and limits what a stolen Admin account exposes silently.

## Considered Options

- Mandatory four-eyes on every production Release (Publisher must differ from every Designer), with or without an audited break-glass path. Rejected by the owner: it adds friction and the three roles are enough for EGX's needs.
- Admin sees all Business Records automatically: rejected, no trail and full exposure on account compromise.

## Consequences

Who receives Reviewer and Admin is the real control, so those grants should be few and audited. Every Publish is audited with the acting user.
