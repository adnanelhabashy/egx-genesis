# Checkpoint 6: after #85 (end of Phase 3)

> **Draft, not yet run.** Written from the issues before the screens exist. When #85 merges, we walk every step in a browser, correct the button names and messages, and remove this note.

About 40 minutes. This one tests the system as a Listed Company sees it: from outside, through the gateway only. It also covers #76. The start command for the gateway setup is added to the [README](README.md) by #76.

**Users:** Preparer A and Preparer B (two Partners, from checkpoint 5), each with a second factor (OTP app); an Examiner on the internal network; one EGX staff user.

## A. Only the External Runtime is reachable (#76)

Use the gateway address from the README, as if you were on the internet.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | Open the External Application's address | The Runtime, over HTTPS | ☐ |
| A2 | Open /studio, /elsa, /admin and /api/admin/applications on the same address | 404 for every one | ☐ |
| A3 | Open the Keycloak admin console through the gateway | Not reachable | ☐ |
| A4 | Open an internal (non-External) Application through the gateway | Refused | ☐ |
| A5 | Look at the login page | A link to the privacy notice, in Arabic and English | ☐ |

## B. Login with MFA (#76)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Log in as Preparer A with the password only | Keycloak asks for the OTP code; no way past without it | ☐ |
| B2 | Enter the OTP code | Logged in to the Runtime | ☐ |
| B3 | Enter a wrong password several times | The account is locked for a while (brute-force protection) | ☐ |
| B4 | Log in through the gateway as EGX staff without an allowed role | Refused | ☐ |
| B5 | Log out | Logged out; the back button does not bring the session back | ☐ |

## C. The Partner Disclosure (#85)

Switch Preparer A to Arabic.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | Preparer A starts a Disclosure: Localised Text in Arabic and English, a PDF attachment | Saved; the attachment goes Quarantined, then Clean | ☐ |
| C2 | Submit | A Receipt with reference, number, UTC time and hash | ☐ |
| C3 | Open **My Disclosures** | The Disclosure, status Submitted, with its Receipt | ☐ |
| C4 | The Examiner (internal network) Returns it with a note | Preparer A sees the note in My Disclosures | ☐ |
| C5 | Preparer A corrects and resubmits | Submission 2 with a new Receipt; Submission 1 is unchanged | ☐ |
| C6 | The Examiner Accepts | Preparer A sees status Accepted | ☐ |
| C7 | Preparer B logs in and opens My Disclosures | Empty: no Company A Disclosure, and no count of them | ☐ |
| C8 | Preparer B opens Company A's Disclosure address | 404 | ☐ |
| C9 | Watch the browser's network tab during C1 to C6 | Every file loads from the platform; nothing from the internet | ☐ |

## Known limits: do not report these

- Endpoints for external systems, tokens and integrations come in Phase 4 (checkpoint 7).

## If a step fails

Send the step number (for example "C7") and a screenshot.
