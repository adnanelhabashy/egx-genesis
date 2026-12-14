# Checkpoint 5: after #79, #82 and #243

> **Draft, not yet run.** Written from the issues before the screens exist. When the last of these issues merges, we walk every step in a browser, correct the button names and messages, and remove this note.

About 45 minutes. First do "Start the system" in the [README](README.md). This checkpoint also covers #77, #80, #81, #83, #84, #185, #192, #241 and #242. External access from the internet (#76) is in checkpoint 6.

**Users:** Sara (Admin); two Partners, Company A and Company B, each with a Partner Administrator and a Preparer; an Examiner. Section A creates the Partner users.

## A. Partners and their users (#243, #242)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Sara, open https://dev.localhost:5235/admin/partners and create Company A with its first Partner Administrator (an email) | Company A in the list; **Create** stays off until the name and a valid email are filled | ☐ |
| A2 | Open the invitation email (the dev mail viewer named in the README) and set a password and second factor | The Partner Administrator logs in | ☐ |
| A3 | As that Administrator, invite a Preparer; the Preparer completes the email setup | The Preparer logs in, with only the roles granted | ☐ |
| A4 | As the Partner Administrator, try to grant an EGX or Studio role | Refused | ☐ |
| A5 | Confirm the access review | "Last confirmed" shows today's date | ☐ |
| A6 | Remove a user | Removed and audited | ☐ |
| A7 | Repeat A1 to A3 for Company B | Company B with its own users | ☐ |

## B. Partner scoping (#77)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Preparer A starts a Disclosure | Created, owned by Company A | ☐ |
| B2 | Preparer B lists records and opens the Task Inbox | Nothing of Company A | ☐ |
| B3 | Preparer B opens Company A's record by its address | "Not found" (404), not "forbidden" | ☐ |
| B4 | Sara gives Preparer B an Application Role marked cross-Partner; Preparer B opens Company A's record again | It opens; the audit shows `partner.cross_access`. (EGX staff with no Partner already see every Partner's records; the cross-Partner role is for Partner Users.) | ☐ |

## C. Attachments (#79, #241)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | Preparer A uploads a PDF and tries to open it at once | Quarantined; it cannot be opened until the scan says Clean | ☐ |
| C2 | Wait for the scan | Clean; now it opens | ☐ |
| C3 | Upload a file renamed to .pdf that is not a PDF | Rejected | ☐ |
| C4 | Upload a PDF with JavaScript inside, or a ZIP with very many files | Rejected before it is stored | ☐ |
| C5 | Upload the EICAR test file (README says how) | Isolated as infected; the uploader is told | ☐ |
| C6 | Preparer B opens Company A's attachment address | 404 | ☐ |

## D. Submissions and Receipts (#80, #81)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | Preparer A fills a Localised Text field: Arabic in one box, English in the other | Arabic right to left, English left to right | ☐ |
| D2 | Submit at the Submission Point step | A Receipt with reference, number, server UTC time and content hash | ☐ |
| D3 | The Examiner Returns it; Preparer A resubmits | Submission 2; Submission 1 and its Receipt unchanged | ☐ |
| D4 | The Examiner opens the record page | Both Submissions newest first, with Receipts and Clean Attachment downloads only | ☐ |
| D5 | Search for a name written with different alef forms and a diacritic | All spellings match | ☐ |

## E. Notifications, Delegation and Due Times (#82, #84, #83)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | Assign a task to a user; check the bell and the dev mail viewer | Both: a short message and a link that needs login; no business data in the email | ☐ |
| E2 | Mark the notification read | The count clears | ☐ |
| E3 | Open /delegations; delegate your Examiner tasks to a colleague who is also an Examiner, for this week | Saved; delegating to someone without the role is refused | ☐ |
| E4 | Assign a new task to you | It goes to the colleague, marked "on behalf of" you; completing it audits both names | ☐ |
| E5 | Set a step's Due Time to a few minutes, with a reminder and an escalation role; let it pass | Reminder, overdue badge, then Escalated and the role notified | ☐ |

## F. Sessions and browser security (#192, #185)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| F1 | Log in on hr and procurement; disable the user in the Keycloak console; wait up to 5 minutes | Both pages answer 401 with no logout click | ☐ |
| F2 | Log in on two subdomains; log out on one | The other is logged out too | ☐ |
| F3 | In the browser developer tools, look at any response, including a 404 | Content-Security-Policy, Strict-Transport-Security, X-Content-Type-Options and Referrer-Policy headers | ☐ |

## Known limits: do not report these

- Access from the internet through the gateway with MFA is checkpoint 6 (#76, #85).

## If a step fails

Send the step number (for example "C5") and a screenshot.
