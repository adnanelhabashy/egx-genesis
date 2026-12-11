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

## Amendment (2026-12-11)

Admin, Reviewer and Creator accounts require MFA in every environment except a developer's own machine, through Keycloak (OTP or WebAuthn; AD-level MFA is accepted when EGX provides it). The most sensitive actions — an Admin granting themselves an Application Role, and Publish, Rollback or package import in production — require a re-login (step-up) no older than 5 minutes. This narrows the original "control comes from role assignment only" for the highest-risk accounts; it does not add a four-eyes rule.
