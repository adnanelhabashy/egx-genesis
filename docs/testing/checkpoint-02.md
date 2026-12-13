# Checkpoint 2: after #177 and #178

> **Draft, not yet run.** Written from the issues before the screens exist. When #177 and #178 merge, we walk every step in a browser, correct the button names and messages, and remove this note. Until then a step can name a screen slightly differently.

About 25 minutes. First do "Start the system" in the [README](README.md). This checkpoint also covers #166, #70, #172, #174 and #176. The Phase 2 issues with nothing to see (#221, #220, #209, #210, #181) are covered by the automated tests.

**Users:** Amira (Creator, starts the Disclosure), Sara (Admin), and a second Business User for the claim race. The README table lists the users #174 adds.

## A. Roles and the Admin (#174)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Sara, open the HR Application's records before granting yourself anything | Access denied: an Admin sees no Business Record without a role | ☐ |
| A2 | In the Admin screen, grant yourself the Examiner role in HR | The grant is saved | ☐ |
| A3 | Open the records again | They open now; the audit shows the grant as self-granted | ☐ |
| A4 | Revoke the role and reload | Access denied again on the next request | ☐ |
| A5 | As Amira (not an Admin), try the grant screen | 403, refused | ☐ |

## B. Server-side Form validation (#70)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | As Amira in Form Studio, set a text field's max length to 3 (the Data Model allows 10). Save Draft; Sara publishes | "Release N published." | ☐ |
| B2 | In the Runtime, submit a 4-character value | Rejected; the error names the field and the max length; nothing is stored | ☐ |
| B3 | In Form Studio, remove **required** from a field the Data Model requires, Save Draft, and Sara presses Publish | Publish fails; the error names the field and the rule | ☐ |

## C. Start a Disclosure (#178)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C0 | As Sara, open https://hr.dev.localhost:5235/studio.html?application=hr and press **Publish** | "Release N published."; the seeded Disclosure Data Model, Forms, Workflow, Entry Point and roles become the active Release | ☐ |
| C1 | As Amira, open https://hr.dev.localhost:5235/ and go to the **Start** section by link (no typing addresses) | The Disclosure Entry Point | ☐ |
| C2 | Fill the Form and double-click **Submit** | One record and one Workflow Instance; both clicks show the same result | ☐ |
| C3 | Submit with an invalid value | Field error; no record is created | ☐ |
| C4 | As a user without the start permission, try to start | 403 | ☐ |

## D. Task Inbox (#177, #166)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | As the user the first step is assigned to, open **My tasks** from the home page | The new task, only HR tasks | ☐ |
| D2 | If the step uses "requester's manager": log in as Amira's manager (Ahmed Mahmoud) | The task is assigned to him, not to a queue | ☐ |
| D3 | For a queued task, two users press **Claim** at the same time | One wins; the other sees a clear "already claimed" message | ☐ |
| D4 | A user with no Membership in HR opens the inbox | The HR task is not there | ☐ |
| D5 | Switch the language to Arabic | The inbox is right to left and in Arabic | ☐ |
| D6 | Work the inbox with the keyboard only (Tab, Enter) | Every action can be reached | ☐ |
| D7 | As Sara, open another user's tasks and reassign one with a reason | Reassigned; a user without the reassign permission is refused | ☐ |

## E. The step's Form and its record (#176, #172)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | Open the task | The step's own Form on the Disclosure record; only the outcome buttons this step allows | ☐ |
| E2 | Change a field, press **Save** (not Complete), reload | The value is kept; the task is still open | ☐ |
| E3 | Open the same task in two tabs; save in one, then save in the other | The second save is refused (409) and shows the newer revision | ☐ |
| E4 | Complete with an outcome | "Completed, processing", which clears when done; the next step's task appears for its user | ☐ |
| E5 | Complete with invalid data | Rejected; the task stays open | ☐ |

## Known limits: do not report these

- No Studio shell, Admin area, Review screen or Releases screen yet (checkpoint 3).
- No record page with history yet (#239, checkpoint 4).
- Partners, Attachments and Notifications come in Phase 3.

## If a step fails

Send the step number (for example "D3") and a screenshot.
