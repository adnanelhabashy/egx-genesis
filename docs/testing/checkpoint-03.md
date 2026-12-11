# Checkpoint 3: after #214, #215, #216 and #217

> **Draft, not yet run.** Written from the issues before the screens exist. When the last of these issues merges, we walk every step in a browser, correct the button names and messages, and remove this note.

About 30 minutes. First do "Start the system" in the [README](README.md). This checkpoint also covers #175, #180, #211, #212, #218 and #219.

**Users:** Amira (Creator), Sara (Admin and Reviewer), and one user with no role.

## A. Studio shell and Drafts (#214, #175)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Amira, open https://hr.dev.localhost:5235/studio/ | A list of your Applications | ☐ |
| A2 | Pick HR | Its Definitions by kind (Form, Data Model, Workflow), each with Draft and active Version | ☐ |
| A3 | Open a Form, a Data Model and a Workflow, using only links | Each editor opens; you never type an address | ☐ |
| A4 | In the Data Model designer, build the Disclosure Entity: amount (number), reason (text), examinerNotes (text), urgent (yes/no). Press **Save Draft** | "Draft saved." No JSON needed | ☐ |
| A5 | Enter a field the server refuses (for example a duplicate name) | The error shows on that field | ☐ |
| A6 | Edit the same Draft in two tabs and save both | The second save shows a conflict (409) and overwrites nothing | ☐ |
| A7 | Press **Discard** on a changed Draft | The editor goes back to the active Version | ☐ |
| A8 | As Sara (Reviewer), open the Data Model | Read-only, no Save button | ☐ |

## B. Review and Publish (#216)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | As Amira, submit the Draft for review | Submitted; Amira has no Publish button | ☐ |
| B2 | As Sara, open the Review screen | The Draft under "Waiting for review", with a diff per Definition, including Workflow expressions | ☐ |
| B3 | Return it with a note | Amira sees the note | ☐ |
| B4 | Amira resubmits; Sara publishes | "Release N published." | ☐ |
| B5 | Make a Draft that cannot publish (for example a Form looser than the Data Model); Sara publishes | The error shows next to the Definition that failed | ☐ |

## C. Releases and Rollback (#217, #212, #211)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | As Sara, open the HR Releases screen | Every Release with publisher, time and what it contains | ☐ |
| C2 | The host status panel | Each host's active Release and last refresh result | ☐ |
| C3 | Roll back without a reason | Refused; nothing changes | ☐ |
| C4 | Roll back to an earlier Release with a reason | Done; the Form, Data Model and role permissions all go back together; the audit shows the reason | ☐ |
| C5 | Open a Workflow Instance started before the Rollback | It still runs on its own Release | ☐ |
| C6 | Publish two Forms (for example "intake" and "review") and open each in the Runtime | Each shows its own Form | ☐ |

## D. Admin area (#215, #218)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | As Sara, open https://hr.dev.localhost:5235/admin | The Admin area | ☐ |
| D2 | Create an Application "demo" | Created and in the list | ☐ |
| D3 | Open https://demo.dev.localhost:5235/ and log in | Login works, with no Keycloak console change | ☐ |
| D4 | Grant a user Membership in demo with the picker: type two letters | Matching users and groups; the grant is listed and audited | ☐ |
| D5 | Grant and revoke Creator and Reviewer | Both audited | ☐ |
| D6 | As the user with no role, open /admin | Refused (403), and no Admin links in the menu | ☐ |
| D7 | Open /admin/offboard for a user with open tasks | Their tasks, grants and Memberships; force-release and reassign work with a reason | ☐ |

## E. Language and production build (#180, #219)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | Switch to Arabic in the Studio, reload | Arabic, right to left, still Arabic after the reload | ☐ |
| E2 | Log out and in again | The language you chose is kept | ☐ |
| E3 | Start the production build (the command #219 adds; this page gets it when #219 merges) and open /studio/ | 404: production has no Studio; /admin still works | ☐ |

## Known limits: do not report these

- No record page with history yet (#239, checkpoint 4).
- Partners, Attachments and Notifications come in Phase 3.

## If a step fails

Send the step number (for example "C4") and a screenshot.
