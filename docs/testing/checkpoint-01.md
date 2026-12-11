# Checkpoint 1: after #190

About 10 minutes. First do "Start the system" in the [README](README.md).

## A. Nobody gets in without login (the #190 change)

Open a **new private window** for this part, and do not log in.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | Open https://hr.dev.localhost:5235/api/tasks | Error **401** | ☐ |
| A2 | Open https://hr.dev.localhost:5235/api/design/applications/hr/draft | Error **401** | ☐ |
| A3 | Open https://hr.dev.localhost:5235/healthz | `{"status":"ok"}` (this one is public on purpose) | ☐ |
| A4 | Open https://hr.dev.localhost:5235/runtime.html | "Sign in to use this Application." | ☐ |
| A5 | Open https://hr.dev.localhost:5237/workflows/definitions | The login page, not the Studio | ☐ |

Close the private window.

## B. Login

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | In a normal window, open https://hr.dev.localhost:5235/ and log in as **amira.hassan** | Name Amira Hassan, Department Disclosure Operations, Manager Ahmed Mahmoud | ☐ |
| B2 | Open https://hr.dev.localhost:5235/?culture=ar | The same page in Arabic, right to left | ☐ |
| B3 | Open https://procurement.dev.localhost:5235/ | Her profile, with no second login | ☐ |

## C. Build and Publish a Form

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | As Amira, open https://hr.dev.localhost:5235/studio.html?application=hr | The Form builder | ☐ |
| C2 | Drag **Text Field** onto the Form. In the window that opens, press **Save** | The field is on the Form | ☐ |
| C3 | Press **Save Draft** | "Draft saved." | ☐ |
| C4 | Press **Publish** | "Publish failed (403)." Correct: a Creator may not Publish her own work | ☐ |
| C5 | In a private window, open the same address and log in as **sara.adel**. Press **Publish** | "Release 1 published." (the number grows each time) | ☐ |
| C6 | As Amira, open https://hr.dev.localhost:5235/runtime.html | Your Form | ☐ |
| C7 | As Amira, open https://procurement.dev.localhost:5235/studio.html?application=procurement | "Could not load the Draft (403)." Correct: she has no Membership there | ☐ |

## D. Elsa Studio (the Workflow designer)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | As Amira, open https://hr.dev.localhost:5237/workflows/definitions | The Workflow list | ☐ |
| D2 | Press **Create workflow**, type a Name, press **Ok** | The designer opens | ☐ |
| D2b | On the left open **Console**, drag **Write Line** onto the dotted area, press the save icon at the top | "Workflow saved" | ☐ |
| D3 | Open https://hr.dev.localhost:5237/workflows/definitions again | Your Workflow is in the list | ☐ |
| D4 | Open https://procurement.dev.localhost:5237/workflows/definitions | Error **403**, access denied | ☐ |

## Known limits: do not report these

- An address that does not exist answers 404 Not Found, not 401. That is intended (#190).

- **Submit** on the published Form saves nothing yet (#178).
- Form labels are right to left and the component list is Arabic, even in English (#180).
- There is no menu or home page yet; you open each address yourself (#214, #215).
- No Task Inbox page yet (#177).

## If a step fails

Send the step number (for example "C3") and a screenshot.
