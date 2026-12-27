# Checkpoint 5: after #79, #82 and #243

> **Passed on 2026-12-21.** First walked on 2026-12-19 in a browser on `main` with `scripts/try-it.sh`; steps marked ✗ in [those results](#results-of-the-2026-12-19-run) failed or needed a workaround. After their fixes merged (A4 #445, A5 #448, B4 #446, E5 #447), A4, A5, B4 and E5 were re-walked on 2026-12-21 and pass ([re-walk results](#re-walk-of-a4-a5-b4-and-e5-2026-12-21)).

About 60 minutes, plus the setup. First do "Start the system" in the [README](README.md), including **Email** (this checkpoint reads invitation and notification emails). This checkpoint also covers #77, #80, #81, #83, #84, #185, #192, #241 and #242. External access from the internet (#76) is in checkpoint 6.

**Users:** Sara (Admin) and Amira (Creator) from the README; two Partners, Company A and Company B, each with a Partner Administrator and a Preparer (section A creates them); three internal users made in setup: **Mona** (`examiner.one`) and **Tarek** (`examiner.two`), Examiners, and **Laila** (`supervisor.one`), the escalation Supervisor.

**Addresses:** the Admin area is on https://dev.localhost:5235; the Disclosure Application is https://disclosure.dev.localhost:5235 (Partner users land on its home page; internal users open https://disclosure.dev.localhost:5235/runtime.html, because `/` is their profile page). Use one browser profile (or private window) per user.

## Setup (once, about 15 minutes)

Nothing in `try-it.sh` builds the External Disclosure Application, so make it first. Steps 3 to 5 use the Studio's definition editor (Amira, https://dev.localhost:5235/studio/disclosure).

1. **Examiners.** In the Keycloak console (http://127.0.0.1:8080/admin, `admin` / `admin-dev-only`, realm `egx-genesis`) add the users `examiner.one` (Mona Examiner), `examiner.two` (Tarek Examiner) and `supervisor.one` (Laila Supervisor), each with an email, **Email verified** on and a non-temporary password.
2. **Application.** As Sara, on https://dev.localhost:5235/admin create the Application `disclosure` (name "Disclosure"), mark it **External**, and grant Membership to Amira (Creator) and to Mona, Tarek and Laila.
3. **Data Model `Disclosure`:** `title` (string, required), `summary` (localisedText, required languages `both`), `deed` (attachment), `status`, `returnNote`, `reference` (string) and `submittedAt` (datetime). My Disclosures sorts on `submittedAt` and shows `reference`; without them the Partner home page shows "Could not load your Disclosures (400)".
4. **Forms:** `disclosure.submit` with `title`, `summary` (Localised text) and `deed` (Attachment, label "Board minutes"); `disclosure.reviewL1` with the same three plus a Text Area `returnNote`.
5. **Workflow** (Elsa Studio, from **Workflow designer**): Human Task **Submit Disclosure** (Form `disclosure.submit`, rule `requester`, **Submission Point** on, outcome `Submit`) → Update Record `status = Submitted` → Human Task **Review Disclosure** (Form `disclosure.reviewL1`, role `Examiner`, outcomes `Accept`, `Return`; **Due after** `PT5M`, **Reminder offsets** `-1`, **Escalate after** `1`, **Escalation role** `Supervisor`) → `Accept` ends, `Return` sets `status = Returned` and goes back to **Submit Disclosure**. This is the #85 Workflow plus a Due Time; `web/tests/partner-disclosure.mjs` builds the same graph.
6. **Roles:** `Preparer` (view Form; start the Workflow; read, create and write `Disclosure`; read every field; write `title`, `summary`, `deed`), `Examiner` and `Supervisor` (view Form; read and write `Disclosure` and every field), `Workflow` (read and write `Disclosure` and `status`, grantee `workflow:<id>`). Only `Preparer` is a Partner Role: in its RolePermissions editor tick **Partner Role** before publishing, and leave it unticked on `Examiner`, `Supervisor` and `Workflow` (#445), or the Partner Administrator cannot grant `Preparer`. Entry Point `submit`: Form `disclosure.submit`, the Workflow, Entity `Disclosure`.
7. Amira submits for review; Sara publishes (**Release 1 published.**). Sara grants `Examiner` to Mona and Tarek and `Supervisor` to Laila.

For E4 you also need a step assigned **by name** (Delegation only moves new tasks assigned to a person, never role queues or reassignments, ADR-0048). Make a second Application `notes` the same way: Data Model `Note` (`text`), Forms `note.start` and `note.approve`, a Workflow with one Human Task **Approve note** whose **Assignee** is Mona (rule `user`, outcome `Done`), role `Examiner` (view Form, start the Workflow, read, create and write `Note`) granted to Mona and Tarek, Entry Point `start`.

## A. Partners and their users (#243, #242)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Sara, open https://dev.localhost:5235/admin/partners, type Company A and its first Partner Administrator's email, press **Create Partner** | Company A and the email in the list. **Create Partner** stays greyed out until the name and a valid email are filled | ☐ |
| A2 | In the mail viewer, open "Update Your Account" for that email and press the link. Set a password, scan the QR code into an OTP app and enter the code, then fill first and last name | "Your account has been updated." Then open https://dev.localhost:5235 and log in with password and OTP code: your profile page | ☐ |
| A3 | As that Administrator, open https://dev.localhost:5235/admin/partners/{partner id} (the Partner's name in Sara's list links there; the Administrator has no menu link to it yet). Type the Preparer's email, press **Invite**; the Preparer completes the email as in A2. Sara grants the Preparer Membership of `disclosure`; the Administrator types `Preparer` in the Preparer's **Role** box and presses **Grant** | The Preparer in the table with Roles "Preparer". The Role box grants only roles of Applications the person is a Member of | ☐ |
| A4 | As the Partner Administrator, grant `Creator`, then `Examiner` | `Creator`: "EGX and Studio roles cannot be granted or revoked here." `Examiner` (an internal EGX role) must be refused too (#445). The screen shows the same text for both; the response code tells them apart: `design_time_role` for `Creator`, `not_partner_role` for `Examiner` | ☐ |
| A5 | Press **Confirm review** (Review period start = today) | Every row shows "Last confirmed: <today, time>". A Partner made just now works at once: its first review opens when the Partner is created (#448) | ☐ |
| A6 | Invite a throwaway email, then press **Remove** on its row | The row goes; Sara's Audit shows `partner.user_removed`; the Keycloak account is disabled | ☐ |
| A7 | Repeat A1 to A3 for Company B | Company B with its own Administrator and Preparer | ☐ |

## B. Partner scoping (#77)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Preparer A, on https://disclosure.dev.localhost:5235, presses **submit**, fills the Form (C and D1 below) and presses **Start** | A new task **Submit Disclosure** in **My tasks**; the record belongs to Company A | ☐ |
| B2 | Preparer B opens **My tasks** and the home page | "You have no tasks." and "No Disclosures yet." | ☐ |
| B3 | Preparer B opens https://disclosure.dev.localhost:5235/records/Disclosure/{Company A's record id} | "Record not found or not available." (a 404, not "forbidden") | ☐ |
| B4 | Mark the `Supervisor` role cross-Partner, grant it to Preparer B, and open Company A's record again. There is no screen for the mark yet: as Sara, `PUT /api/admin/applications/disclosure/roles/Supervisor/cross-partner` with `{"crossPartner":true}` (#446; replace `disclosure` with the Application's slug); the change is audited as `role.cross_partner_changed` | The record opens; Sara's Audit shows `partner.cross_access`. Revoke the role afterwards. (EGX staff with no Partner already see every Partner's records.) | ☐ |

## C. Attachments (#79, #241)

Make the test files first: `minutes.pdf` (any small PDF), a file with an `.exe` header renamed `fake.pdf`, a PDF with an `/OpenAction` JavaScript entry, a `.docx` with more than 256 files inside, and a real `.docx` that also holds the EICAR test string (https://www.eicar.org) as an extra file. A bare EICAR file renamed `.pdf` is refused by the type check before it is scanned.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | In **Board minutes**, choose `minutes.pdf` and at once open its download address | "The file is being scanned."; the download is 404 until the scan says Clean | ☐ |
| C2 | Wait a few seconds | "The file is ready. Download the file"; the download opens the PDF | ☐ |
| C3 | Choose `fake.pdf` | "This file type is not supported." | ☐ |
| C4 | Choose the PDF with JavaScript, then the `.docx` with many files | "The file was refused: its type, size or content is not allowed." for both; nothing is stored | ☐ |
| C5 | Choose the EICAR `.docx` | "The file is being scanned.", then "The file is infected and was not saved."; it cannot be downloaded | ☐ |
| C6 | Preparer B opens Company A's attachment address (`/api/attachments/{id}`) | 404 | ☐ |

## D. Submissions and Receipts (#80, #81)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | In **Summary**, type Arabic in **العربية (Arabic)** and English in **English (الإنجليزية)**, then **Start** | Arabic right to left, English left to right; both are saved (an empty box gives "Required.") | ☐ |
| D2 | In **My tasks**, open **Submit Disclosure** and press **Submit** | On the home page, My Disclosures shows the reference, time and "Submitted"; **Receipt #1** shows reference `EGX-…-000001`, submission number #1, the time (in your time zone) and a `sha256:` content hash | ☐ |
| D3 | Mona opens **Review Disclosure** from **My tasks**, writes a **Return note** and presses **Return**; Preparer A opens **Receipt #1**, then submits the returned task again | Receipt #1 shows the Return note; the row then shows **Receipt #2** (`…-000002`) and "Submitted" | ☐ |
| D4 | Tarek opens the record page (the **Record** link in his task, or `/records/Disclosure/{id}`) | **Submissions**: #2 above #1, each with reference, hash and a `minutes.pdf` download; #1's hash unchanged | ☐ |
| D5 | Search the Disclosures for `احمد` when the title says `أحمد`, and for `اِفصاح` (with a kasra) when it says `إفصاح` | All spellings match. The search is the Grid search (#101): add a Grid on `Disclosure` with search, or call `/api/records/Disclosure?q=…` while signed in | ☐ |

## E. Notifications, Delegation and Due Times (#82, #84, #83)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | After D2, look at Mona's bell and the mail viewer | The bell shows 1. The email "A new task is waiting in the queue · Disclosure." holds only that line and the path `/tasks`; no business data | ☐ |
| E2 | Open the bell | The count clears | ☐ |
| E3 | As Mona in `notes`, open **Delegations**, pick **Examiner**, pick Tarek, set From today and To in six days, press **Delegate** | The delegation in the list with **Revoke**. Only colleagues who hold the role are offered | ☐ |
| E4 | Mona starts a note (**start**, then **Start**) | Tarek's **My tasks** shows "Approve note · on behalf of …"; when he completes it, Sara's Audit has `task.completed` with Tarek as actor and Mona as `onBehalfOf` | ☐ |
| E5 | Leave the next **Review Disclosure** untouched for 7 minutes | At 4 minutes "A task assigned to you is due." to the Examiners; at 6 minutes Laila gets "A task assigned to you was escalated." and her **My tasks** shows it **Escalated** and **Overdue**. Laila can open it and **Reassign** it | ☐ |

## F. Sessions and browser security (#192, #185)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| F1 | Log in as Tarek on `disclosure` and `notes`; disable him in the Keycloak console; wait up to 5 minutes | Both answer 401 with no logout click. Enable him again afterwards | ☐ |
| F2 | Log in as Mona on `disclosure` and `notes`; on `notes`, open the user menu and press **Sign out** | `disclosure` is logged out too | ☐ |
| F3 | In the browser developer tools, look at any response, including a 404 | Content-Security-Policy, Strict-Transport-Security, X-Content-Type-Options and Referrer-Policy | ☐ |

## Known limits: do not report these

- Access from the internet through the gateway with MFA is checkpoint 6 (#76, #85).
- The record page shows an Attachment as its id, a Localised Text in one language, and actors as ids.

## Results of the 2026-12-19 run

Walked with Playwright against `try-it.sh` on `main` at 923494b, one browser context per user, screenshots kept locally. ✓ passed, ✗ failed or needed a workaround.

| Step | Result |
|---|---|
| A1, A2, A3, A6, A7 | ✓ (A3: no menu link to the Partner Users screen, #450) |
| A4 | ✗ `Creator` refused, but `Examiner` was **granted** to the Preparer: a Partner Administrator can hand out internal roles (ADR-0041 says never EGX roles). #445 |
| A5 | ✓ after the Worker's review job ran; ✗ for a Partner created since the last run. #448 |
| B1, B2, B3 | ✓ |
| B4 | ✓ at runtime; ✗ no screen or API marks a role cross-Partner (SQL only). #446 |
| C1 to C6 | ✓ (C5 with the EICAR `.docx`) |
| D1 | ✗ then fixed here: typed Localised Text was dropped and the Form sent `{"ar":"","en":""}` |
| D2 | ✓ |
| D3 | ✗ then fixed here: **Return** failed with `attachment_not_bindable` because the review Form resent the already-bound Attachment |
| D4 | ✓ |
| D5 | ✓ through the search API; no Grid screen was walked |
| E1 | ✓ bell and email; the link is the bare path `/tasks`, not clickable. #449 |
| E2, E3, E4 | ✓ (E4 inbox shows "on behalf of" a user id, not the name) |
| E5 | ✓ reminder, Overdue, Escalated and Laila's email; ✗ Laila's **My tasks** lists the task but opening it says "The task was not found.", and the claimant's list hides it: only an Admin's reassignment (API) got it moving. #447 |
| F1 | ✓ both 401 between 282 s and 302 s after the disable |
| F2, F3 | ✓ |

Also found and fixed here: `try-it.sh` pointed the Reporting, Outage Notice and Integrations modules at the automated-test database (every Runtime page got a 500 from `/api/runtime/outage-notices`), and it kept a stale `web/node_modules` (the build failed on a missing Telerik package).

## Re-walk of A4, A5, B4 and E5, 2026-12-21

Walked with Playwright against `try-it.sh` plus Mailpit on `main` at fcf7cba, with a fresh External Application built to this guide's setup and two new Partners, one browser context per user.

| Step | Result |
|---|---|
| A4 | ✓ `Creator` → 400 `design_time_role`; `Examiner` → 400 `not_partner_role`, not granted. The screen shows the same text for both ("EGX and Studio roles cannot be granted or revoked here."), so `not_partner_role` is visible only in the response. |
| A5 | ✓ a new Partner's **Confirm review** → 204 and every row shows "Last confirmed" at once (no wait for the Worker). |
| B4 | ✓ the other Partner's Preparer gets "Record not found or not available."; the Admin marks `Supervisor` cross-Partner (204), grants it, and the record opens. Audit has `role.cross_partner_changed` and `partner.cross_access`. |
| E5 | ✓ the reminder reaches both Examiners and the escalation reaches Laila; Laila's **My tasks** shows **Escalated** and **Overdue**, the task opens, **Reassign** to Tarek → "Reassigned.", and it is in Tarek's **My tasks**. |

## If a step fails

Send the step number (for example "C5") and a screenshot.
