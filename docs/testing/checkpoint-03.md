# Checkpoint 3: after #214, #215, #216 and #217

About 45 minutes. First do "Start the system" in the [README](README.md). This checkpoint also covers #175, #180, #211, #212, #218 and #219.

**Users:** Amira (Creator in HR), Sara (Platform Admin), Ahmed (no Admin role, Amira's manager).

**Addresses:** the Runtime is https://hr.dev.localhost:5235/runtime.html (the bare `/` is the login profile page). The Studio, Review and Admin area are on the platform domain: https://dev.localhost:5235/studio/, https://dev.localhost:5235/review?application=hr and https://dev.localhost:5235/admin; opening them on the HR host redirects you there (ADR-0020). Run the sections in order: later steps use what earlier steps made.

## A. Studio shell and Drafts (#214, #175)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Amira, open https://dev.localhost:5235/studio/ | A list of your Applications | ☐ |
| A2 | Pick HR | Its Definitions with kind, key, Draft, active Version and status. Before the first Release the status is "Not published yet" | ☐ |
| A3 | Open **Form · disclosure**, **DataModel · Disclosure** and the Workflow **disclosure**, using only links | Each editor opens. The Workflow opens in Elsa Studio (port 5237). You never type an address | ☐ |
| A4 | In **DataModel · Disclosure**, press **Add field**, name it `urgent`, type `boolean`, and press **Save Draft** | "Draft saved." The `incidentDate` (date) and `amount` (decimal, precision 18, scale 2) fields keep their types. No JSON needed | ☐ |
| A5 | Add two fields with the same name and press **Save Draft** | "Field "…" is defined twice." next to the second field; nothing is saved | ☐ |
| A6 | Open the same Data Model in a second tab, change a field name in each tab and press **Save Draft** in both | The second save shows "Someone else saved this Data Model. Reload before saving." and overwrites nothing | ☐ |
| A7 | After B4 (there is an active Version then), change a field and press **Discard** | The fields go back to the active Version. Before the first Release, **Discard** is greyed out | ☐ |

## B. Review and Publish (#216)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | As Amira, press **Review** in the Studio menu, then **Submit for review** | "Draft submitted for review." Amira has no **Publish** button here or in the Form editor | ☐ |
| B2 | As Sara, open the Review screen (https://dev.localhost:5235/review?application=hr) | "Waiting for review", and the changed paths per Definition (for example `fields.urgent`) | ☐ |
| B3 | Write a note under one Definition and press **Return to Creator** | "Draft returned with the note." Amira's Review screen shows "Reviewer note: …" | ☐ |
| B4 | Amira submits again; Sara presses **Publish** | "Release N published." | ☐ |
| B5 | As Amira, in **Form · disclosure** add a Text Field with the key `extra` (not a field of the Data Model), **Save Draft**, submit; Sara presses **Publish** | The error `component key "extra" is not a field of Entity "Disclosure"` under **Form · disclosure**; nothing publishes. Remove the field again and save | ☐ |

## C. Releases and Rollback (#217, #212, #211)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | As Sara, open **Administration**, press **Open** on HR, then **Releases** | Every Release with publisher, time and its pinned Definitions. A Release from before Manifest v2 shows an empty pins cell | ☐ |
| C2 | The **Hosts** table below it | Each host's active Release and last result ("confirmed") | ☐ |
| C3 | Press **Rollback** on an earlier Release and leave **Reason** empty | **Roll back** stays greyed out; nothing changes | ☐ |
| C4 | Write a reason and press **Roll back** | The host table shows the earlier Release. **Administration → Audit** shows `release.rolled_back` with your reason | ☐ |
| C5 | As Amira, open the Runtime and start **disclosure**. As Sara, roll back to another Release, then open **Administration → HR → Running instances** | The instance still shows the Release it started on | ☐ |
| C6 | As Ahmed, open **My tasks** and the **Manager review** task | The review Form (with **note**), not Amira's start Form: each Form shows its own fields | ☐ |

## D. Admin area (#215, #218)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | As Sara, open https://dev.localhost:5235/admin | The Admin area: Applications, **Offboard a leaver**, **Audit** | ☐ |
| D2 | Create an Application with slug `demo` and a name | Created and in the list | ☐ |
| D3 | In a private window, open https://demo.dev.localhost:5235/runtime.html and log in as Amira | Login works, with no Keycloak console change | ☐ |
| D4 | Press **Open** on demo. In the search box type `am`, pick Amira, tick **Creator** and press **Grant** | Matching users and groups; the grant is listed. **Audit** shows `membership.granted` | ☐ |
| D5 | Press **Revoke**, then grant Amira **Reviewer** only | Both in **Audit**. As Amira, a demo Draft (for example a Data Model) opens read-only: "Read-only: a Reviewer cannot save.", no **Save Draft** | ☐ |
| D6 | As Ahmed, open https://dev.localhost:5235/admin | "You do not have the Admin role." and no **Administration** link in the menu | ☐ |
| D7 | As Sara, open **Offboard a leaver**, search `ah` and pick Ahmed | His open tasks, Membership and roles. Pick a user under **Reassign to**, write a reason, press **Reassign open tasks**: "Offboarding actions applied." The button stays greyed out without a target and a reason | ☐ |

## E. Language and production build (#180, #219)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | Switch to Arabic in the Studio, reload | Arabic, right to left, still Arabic after the reload | ☐ |
| E2 | Sign out and in again | The language you chose is kept | ☐ |
| E3 | In a terminal: `node --test web/tests/production-build.mjs` and `dotnet test src/EgxGenesis.Api.Tests --filter "FullyQualifiedName~ProductionBundleTests"` | Both pass: the production bundle holds the Runtime only, and a production host answers 404 for the Studio while the Runtime and Admin still work | ☐ |

## Known limits: do not report these

- The Releases publisher and the Membership list show user ids, not names.
- The Review screen lists a Workflow change as `content`; open it in Elsa Studio to read the expressions.
- No record page with history yet (#239, checkpoint 4).
- Partners, Attachments and Notifications come in Phase 3.

## If a step fails

Send the step number (for example "C4") and a screenshot.
