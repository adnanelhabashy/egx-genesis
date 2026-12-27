# Checkpoint 10: after #165, #236, #237 and #238 (Phase 7, plugins)

> **Draft, not yet run.** Written from the issues before the screens exist. When the last of these issues merges, we walk every step in a browser, correct the button names and messages, and remove this note.

About 30 minutes. First do "Start the system" in the [README](README.md). This checkpoint covers #162 (ADR-0056), #163, #165, #236, #237 and #238. Plugins are shipped in the image by CI and enabled per Application; nobody uploads code from the browser.

**Users:** Sara (Admin and Reviewer), Amira (Creator), a user who is not an Admin. Two Applications, A and B.

## A. Enable a plugin per Application (#163)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Sara, open Application A's **Plugins** page | The shipped plugins, each with enable and disable | ☐ |
| A2 | Look for a way to upload code | None exists | ☐ |
| A3 | Enable "Write audit note" for A; open A's Elsa Studio | The Activity is in the palette | ☐ |
| A4 | Open B's Elsa Studio | The Activity is not there | ☐ |
| A5 | As the non-Admin, open the Plugins page | 403 | ☐ |
| A6 | Publish a Workflow that uses the Activity; start it; disable the plugin; start again | The first instance completes; the new start is refused ("plugin disabled"); enable and disable are audited | ☐ |

## B. Form component plugin (#238)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Enable the Stars component (`egx.stars`) for A; open a Form in A's Studio | Stars in the English Studio, «تقييم» in the Arabic Studio; its settings have no Logic, Custom Validation, JSONLogic Validation, Calculated Value, Conditional, length, pattern, mask, prefix, suffix or placeholder settings | ☐ |
| B2 | Place it on the Form (bound to an integer Data Model field); publish; open the Form in the Runtime | A native radio group of 1–5 (plus No rating when optional) saves an integer; nothing loads from the internet | ☐ |
| B3 | In B, try to publish a Form with a stars field | Not in the palette; Publish fails with `invalid_form` ("component 'stars' is not enabled for this Application") | ☐ |

## C. Rule function plugin (#237)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | With money-round off, publish a Rule that uses it | Refused: not enabled for this Application | ☐ |
| C2 | Turn it on; publish; enter 2.345 in the Runtime Form | Shows 2.34, in the browser and after saving | ☐ |

## D. Connector plugin (#236)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | Enable the sample Connector for A; make a Data Source of that kind | Its secret is a `bao://…` reference only | ☐ |
| D2 | Press **Test** | Works | ☐ |
| D3 | In B, try the same kind | Not offered | ☐ |

## E. Install an Application template (#165)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | As Sara, install a template as a new Application with a new slug | A new Application with a **Draft**, nothing published | ☐ |
| E2 | Install the same template again with another slug | A second, separate Application; no shared records | ☐ |
| E3 | Install a template that needs a plugin that is not installed | Refused with a clear message | ☐ |
| E4 | The Reviewer publishes the installed Draft after mapping Data Sources | Published | ☐ |

## Known limits: do not report these

- In production, templates are installed in test and moved as packages (checkpoint 9, B); production has no template install.

## If a step fails

Send the step number (for example "B3") and a screenshot.
