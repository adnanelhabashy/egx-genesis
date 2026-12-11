# Checkpoint 9: after #248 (end of Phase 6)

> **Draft, not yet run.** Written from the issues before the servers exist. When #248 merges, we run every step on the test environment, correct names and commands, and remove this note.

About half a day, with an operator. This checkpoint is on the **test environment servers**, not your laptop: it proves EGX can install, run, back up and recover the platform. It covers #111, #113, #187, #188, #191, #206 to #208, #222, #224 to #232 and #248. Commands come from `docs/runbooks/`; each step names the runbook.

**People:** the operator who installs; a second person who rebuilds from the runbook alone; the first Admin (an EGX AD account); a Partner User with MFA; the OpenBao key holders.

## A. Install from empty servers (#248, #222, #206)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | The second person installs test from `docs/runbooks/install.md` alone, asking nobody | It finishes; `scripts/verify-install.sh` exits 0 | ☐ |
| A2 | The first Admin logs in with their EGX AD account | The Admin shell, with no seed user or seed SQL | ☐ |
| A3 | A Partner User logs in | OTP is required | ☐ |
| A4 | Open https://harbor.local | Harbor; every running image comes from it, pinned by digest | ☐ |

## B. Move an Application to production (#224, #225, #226)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | On test, export the Disclosure Application's Release | A zip with a content hash; no Memberships, grants, records or secrets inside | ☐ |
| B2 | On production, open /studio and /elsa/api | 404 for both: no design tools in production | ☐ |
| B3 | Open /admin/import; upload the zip; map each Data Source; Publish | The Release activates and is audited; the screen lists what the Admin must set up (roles, Memberships) | ☐ |
| B4 | Import a broken package | Refused; the active Release is unchanged | ☐ |
| B5 | Start a Disclosure on production | The Workflow starts on the imported Release | ☐ |

## C. Two of everything (#227, #230, #231, #208)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | During a task completion, stop the database leader (Patroni drill script) | A replica takes over; both app hosts keep serving; the completion commits once | ☐ |
| C2 | Stop one load balancer, then one Keycloak node | Login and task completion still work | ☐ |
| C3 | Stop one OpenBao node | Secrets still readable | ☐ |
| C4 | Stop one SeaweedFS node | Uploaded attachments still download | ☐ |
| C5 | Try to overwrite or delete a file in the audit bucket | Refused | ☐ |

## D. Backups and restore drills (#228, #229, #230)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | Restore the database to a point 15 minutes ago (pgBackRest runbook); time it | Data back to that point, within 4 hours | ☐ |
| D2 | Restore without the backup encryption key | Fails | ☐ |
| D3 | Restore SeaweedFS, Keycloak's database and OpenBao from their backups | Each works as its runbook says | ☐ |
| D4 | Unseal OpenBao | Needs three of the five key holders | ☐ |

## E. Monitoring and alerts (#207, #186, #232)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | Open vmui, then its targets page | Every host and service is up | ☐ |
| E2 | Leave an Incident open more than 15 minutes (or use the alert test in the runbook) | The IncidentAge alert reaches Alertmanager | ☐ |
| E3 | Look in the logs for a business value or a token | None | ☐ |
| E4 | Open Jaeger and find one task completion | One trace across the API, the worker and the database | ☐ |
| E5 | Check the antivirus signatures | Updated from the internal mirror only | ☐ |

## F. Operations (#111, #188, #191, #113, #187)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| F1 | As the Admin, record an Outage Notice covering a task's Due Time; close it | The task's Due Time moves by the outage length; Partners see a banner in Arabic and English with only dates and the reason | ☐ |
| F2 | Archive a test Application with a reason | Records still readable; starting, Publish and Endpoint writes give "archived"; the slug cannot be reused | ☐ |
| F3 | Run the cleanup job | Old rows go; nothing a running instance, active Release or open Incident needs; audit chain still verifies | ☐ |
| F4 | Run the Keycloak login suite against test | Every caller kind passes: internal user, Partner with MFA, token, Service Identity | ☐ |
| F5 | Run the load test | It meets the targets in #187 and is not more than 20% slower than the baseline | ☐ |

## Known limits: do not report these

- The move to GitLab (#112), the penetration test (#114) and the pilot go-live (#115) come after this checkpoint.

## If a step fails

Send the step number (for example "D1"), the command output and a screenshot.
