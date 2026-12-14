# Checkpoint 4: after #75 (end of Phase 2)

> **Draft, not yet run.** Written from the issues before the screens exist. When #75 merges, we walk every step in a browser, correct the button names and messages, and remove this note.

About 45 minutes. First do "Start the system" with `scripts/try-it.sh --reset`, so you start from an empty test database: this checkpoint builds the whole Disclosure from the screens, with no SQL and no curl. It also covers #72, #74, #184, #199, #213, #239, #240 and #249.

**Users:** one person per role: Creator, Reviewer, Preparer, Company Approver, Examiner L1, Examiner L2. Sara (Admin) grants the roles in the Admin area. The README table lists the users the realm has for this.

**Addresses:** the Studio, Review and Admin area are https://dev.localhost:5235/studio/, https://dev.localhost:5235/review?application=hr and https://dev.localhost:5235/admin (ADR-0020). The Runtime is https://hr.dev.localhost:5235/runtime.html.

## A. Build the Disclosure Application (Studio, as the Creator)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | In the Data Model designer, add the Disclosure Entity: amount (decimal, 2 places), eventDate (date), reason (text), examinerNotes (text), urgent (yes/no). Save Draft | "Draft saved." | ☐ |
| A2 | Build one Form per step (Preparer, Approver, Examiner). Hide examinerNotes from the Preparer's Form | Saved | ☐ |
| A3 | In Elsa Studio, build the Workflow: Preparer → Company Approver → Examiner L1 → Examiner L2, with Accept, Return and Reject, and L1 and L2 marked "different person" | Saved | ☐ |
| A4 | Add an **Evaluate Rule** step (for example "urgent if amount > 1,000,000") and an **Update Record** step that sets the status | Both are in the Activity list and save | ☐ |
| A5 | Submit for review; the Reviewer publishes | "Release 1 published." | ☐ |
| A6 | Change the Data Model by removing a field; Reviewer publishes | Publish fails and names the field: only additive changes are allowed | ☐ |

## B. Run a Disclosure in Arabic

Switch every user to Arabic first.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Preparer starts a Disclosure with amount 0.10 and an event date | Created; amount reads back exactly 0.10 | ☐ |
| B2 | Enter amount 1e5 or three decimal places | Field error | ☐ |
| B3 | Company Approver opens the task and Accepts | The task moves to Examiner L1 | ☐ |
| B4 | Examiner L1 Returns it with a note | The task goes back to the Preparer | ☐ |
| B5 | Preparer corrects and resubmits; Approver Accepts; L1 Accepts | The task reaches Examiner L2 | ☐ |
| B6 | Let the L1 user try to act as L2 (in the screen, and with the API if you can) | Refused both ways | ☐ |
| B7 | L2 Accepts | The Workflow ends; the status set by the Update Record step shows | ☐ |
| B8 | Run a second Disclosure and Reject it at L1 | The Workflow ends as rejected | ☐ |

## C. Record page and history (#239)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | As Examiner L1, open the record from the task (by link) | All readable fields and the full step history, Return included, with who acted and local times | ☐ |
| C2 | As the Preparer, open the same record | examinerNotes is not shown anywhere: Form, record page or history | ☐ |
| C3 | As a user without read access, open its address | "Record not found or not available"; nothing leaks | ☐ |

## D. Admin: instances and audit (#74, #240)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | Publish Release 2 with a small Form change, then open a Disclosure started under Release 1 | It still shows the Release 1 Form | ☐ |
| D2 | As Sara, open the Instances screen; filter by Release 1 and a step | Only matching running instances | ☐ |
| D3 | Cancel two of them with a reason | Cancelled and audited; a finished one reports "already finished" and the rest continue | ☐ |
| D4 | Restart one with a reason | One new instance | ☐ |
| D5 | Open the Audit screen; filter by Application and event; page through | Matching events in local time | ☐ |
| D6 | Press **Verify chain** | "Chain intact" | ☐ |
| D7 | As a non-Admin, open the Audit screen | 403 | ☐ |

## Known limits: do not report these

- Partners, Attachments, Notifications, Delegation and Due Times come in Phase 3 (checkpoints 5 and 6).
- External systems and API calls come in Phase 4 (checkpoint 7).

## If a step fails

Send the step number (for example "B6") and a screenshot.
