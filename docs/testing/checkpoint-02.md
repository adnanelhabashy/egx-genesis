# Checkpoint 2: after #177 and #178

About 30 minutes. First do "Start the system" in the [README](README.md) with `scripts/try-it.sh --reset`. This checkpoint also covers #166, #70, #172, #174, #176, #82 (in-app notifications) and #84. The Phase 2 issues with nothing to see (#221, #220, #209, #210, #181) are covered by the automated tests.

`try-it.sh` prepares the walkthrough as Drafts in the HR Application: a Disclosure Data Model, a start Form and a review Form, a Workflow (Manager review by the requester's manager, then Records review by anyone with the `reviewer` role), the `disclosure` Entry Point, and the `requester` and `reviewer` roles. Amira holds `requester`; Ahmed and Sara hold `reviewer`.

**Users:** Amira (Creator, starts the Disclosure), Ahmed (Amira's manager, reviewer), Sara (Platform Admin, reviewer). Keep two of them signed in at once with a normal and a private window.

**Addresses:** the Runtime is https://hr.dev.localhost:5235/runtime.html (the bare `/` is the login profile page and has no links). Studio, Review and Admin are on the platform domain (#358); Studio pages open directly, for example https://dev.localhost:5235/studio/hr/form/disclosure. Publish is on the Review screen (#216), not in the Form editor.

**Sign out** is the button at the top of the Runtime. Keycloak then asks "Do you want to log out?": press **Logout**, or the next Sign in silently logs the same user back in.

## C0. Publish the walkthrough

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C0 | As Sara, open https://dev.localhost:5235/review?application=hr and press **Publish** | "Release 1 published." | ☐ |

## A. Roles and the Admin (#174)

The seed gives Sara the `reviewer` role, so this section starts by taking it away.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Sara, start a Disclosure as Amira first (C2), then open its record from Ahmed's task (**Record** link) or https://hr.dev.localhost:5235/records/Disclosure/{record id} | The record with its fields and step history | ☐ |
| A2 | Open **Administration**, then **Open** on HR. Search "sara" under Grantee, pick Sara Adel, and press **Revoke role** next to `reviewer` | The role is gone (there is no confirmation message yet) | ☐ |
| A3 | Reload the record | "Record not found or not available." on the next request | ☐ |
| A4 | Back in Administration, pick Sara again and press **Grant role** next to `reviewer`, then reload the record | The record opens again. The audit has `role.revoked` and `role.granted`, both with `selfGranted: True` | ☐ |
| A5 | As Amira (not an Admin), open https://dev.localhost:5235/admin | No **Administration** link in the menu; the page says "You do not have the Admin role." | ☐ |

## B. Server-side Form validation (#70)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | As Amira, open https://dev.localhost:5235/studio/hr/form/disclosure. Hover **Title**, press its edit (gear) button, open **Validation**, set **Maximum Length** to 3, press **Save**, then **Save Draft**. As Sara, open https://dev.localhost:5235/review?application=hr and press **Publish** | "Draft saved.", then "Release 2 published." | ☐ |
| B2 | As Amira in the Runtime, start a Disclosure with the Title "Gift" | "The Workflow was not started; correct these fields:" and "Title must have no more than 3 characters."; nothing is stored | ☐ |
| B3 | Edit **Title** again, clear **Required** on the Validation tab, **Save**, **Save Draft**; Sara presses **Publish** on the Review screen | The error `component "title": required false is looser than Entity "Disclosure" field "title" required true` under **Form · disclosure** | ☐ |

Do B after C to E, or reset with `scripts/try-it.sh --reset` afterwards: B leaves the Title limited to 3 characters.

## C. Start a Disclosure (#178)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | As Amira, open https://hr.dev.localhost:5235/runtime.html | The **Start** section lists `disclosure` | ☐ |
| C2 | Press **disclosure**, fill Title, Incident date and Amount, and double-click **Start** | "The Workflow started. (record id)". One record and one Workflow Instance, not two | ☐ |
| C3 | Start again with a Title longer than 120 characters | "Title must have no more than 120 characters."; nothing is created | ☐ |
| C4 | As Sara (no `requester` role), open the Runtime home | No `disclosure` to start (the server refuses a start from her with 403) | ☐ |

## D. Task Inbox and notifications (#177, #166, #82)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | As Ahmed, open the Runtime and press **Notifications** | "You have a new task · HR."; its link opens the task and the count drops by one | ☐ |
| D2 | Open **My tasks** | "Manager review", Pending, assigned to him as Amira's manager (not a queue), and only HR tasks | ☐ |
| D3 | After E4, "Records review" is queued for Ahmed and Sara. Both open **My tasks** and press **Claim** at the same moment | One gets the task; the other sees "Someone else claimed this task; refreshing…" | ☐ |
| D4 | As Amira, open https://procurement.dev.localhost:5235/runtime.html, sign in (no second password), then **My tasks** | "You have no tasks." No HR task | ☐ |
| D5 | Switch **Language** to العربية | The inbox is right to left and in Arabic | ☐ |
| D6 | Work the inbox and a task with the keyboard only (Tab, Enter) | Every link, filter and button can be reached; Enter opens the task | ☐ |
| D7 | Reassigning another user's task as an Admin | Not walkable: there is no screen for an Admin to see another user's tasks yet. The automated tests cover the API (an Admin reassigns with an audited reason; others get 403) | n/a |

## E. The step's Form and its record (#176, #172)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | As Ahmed, open "Manager review" | The review Form on the Disclosure record: Title, Incident date and Amount read-only, Review note editable; buttons **Save progress**, **Accept**, **Return** only | ☐ |
| E2 | Type a Review note, press **Save progress**, reload | "Progress saved."; after the reload the note is kept and the task is still Pending | ☐ |
| E3 | Open the same task in a second tab. Save a note in the first tab, then save a different note in the second | The second tab shows "The task changed; reloading…" and the first tab's note | ☐ |
| E4 | Press **Accept** | "Completed, processing…", which clears within seconds; "Records review" appears queued for the reviewers | ☐ |
| E5 | Complete with invalid data | Not walkable with this walkthrough: the review step's only editable field has no rule to break. The automated tests cover it | n/a |

## Known limits: do not report these

- No screen for an Admin to see or reassign another user's tasks (D7).
- No confirmation message after granting or revoking a role.
- User ids, not names, in the Admin Memberships list, the record history and the reassign box.
- Entry Points are listed by key (`disclosure`), not by a title.
- The Runtime home says "You are not a member of this Application." for a member who may not view the checkpoint-1 Form `main`.
- The Form builder's component list is in Arabic while the page is in English.
- Partners and Attachments come in Phase 3 (checkpoint 5).

## If a step fails

Send the step number (for example "D3") and a screenshot.
