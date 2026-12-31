# Checkpoint 8: after #107 (end of Phase 5)

> **Reached on 2026-12-30 (#107 merged, PR #500), not yet run.** Steps A1, B4, B6, C5, F2, F3, F5 and F6 were corrected from the code and from the automated browser test. Nobody has walked this guide by hand, so other button names may still differ.
>
> **Cannot be done yet:**
>
> | Steps | Waiting for |
> |---|---|
> | E1 to E3 | #503: no screen requests the storage switch |
> | A2 to A4 | #183 references between Entities (open) |
> | D4 to D6 | #106 custom domains (open) |
> | G4 to G6 (record page, history, Endpoint) | #379 (open) |
> | F1, F3, F4 and the Report in F2 | A machine with the Telerik mirror and licence. Automated tests never checked that a Report displays (AC-20) |
>
> #501 (who may open a Page) was fixed on 2026-12-30 (PR #507), so section B, C5, C7, F5 and the Page part of F2 can be walked now. #504 (Grid filters, PR #510), #508 (Page title, PR #511) and #505 (save messages, PR #512) were fixed by 2026-12-31; steps C5, C8 and D1 include them.
>
> #381 (Detail Lists in a Managed Table) is also open; section G uses the Record Store.

About 60 minutes. First do "Start the system" in the [README](README.md). Section F needs the Telerik package mirror and licence configured (#118 says how; never in the repository). This checkpoint covers #98 to #106, #117, #118, #183, #203 to #205, and the master-detail work of #376 (#377 to #382). The point: a new Application with a table, a Grid, a Dashboard and a Report, built and published **in the browser, with no software release**.

**Users:** Amira (Creator), Sara (Admin and Reviewer), a Reviewer, and Mona Said (a user with a smaller role; she is not in the dev realm; create her in the Keycloak console first, in no group).

## A. Data: Managed Tables and references (#98, #183, #99)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As Amira, open your Application in the Studio. Under **New Definition** choose the kind **Data Model**, a key, **Create**. Set **Storage Mode** to **Managed Table**, use **Add field**, then **Save Draft**. The Reviewer opens **Review** and presses **Publish** | "Draft saved.", then "Release 1 published." | ☐ |
| A2 | Make an Entity Examiner (name) and add to Disclosure a reference field "examiner" to Examiner.name; publish | Published | ☐ |
| A3 | In the Runtime Form, type in the examiner picker, choose one and submit | Saved; reopening shows the name, not an id | ☐ |
| A4 | As a Partner user, pick another Partner's Examiner | "not available"; no id shown | ☐ |
| A5 | Rename a field (retire the old one, add a new one copied from it); publish | Old records still show their value; the old field is not offered in the Form builder | ☐ |

## B. Grids (#101, #102)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Open a Page with a Grid, in Arabic | Arabic headers, right-to-left columns, rows page by page | ☐ |
| B2 | Sort by a column; search an Arabic name with a different alef | Sorted; the name matches | ☐ |
| B3 | Group by a column | Group rows with totals for all rows, not only this page | ☐ |
| B4 | Press **CSV**, then **XLSX** | Files with only the fields your role may read; the XLSX is right to left in Arabic | ☐ |
| B5 | Save a record whose note is `=HYPERLINK("https://evil.test")`; export; open the file | The note is plain text, not a link | ☐ |
| B6 | Export with more than 10,000 rows and no filter | "Export is limited to 10 000 rows. Narrow the filters."; no file | ☐ |

## C. Pages and Dashboards (#203, #204, #205, #104)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | In the Studio, open the Page editor | The palette on the right in Arabic; preview widths switch | ☐ |
| C2 | Move a Component with the keyboard only | It moves | ☐ |
| C3 | Break heading order (for example an h3 under an h1) | Save is off and says why | ☐ |
| C4 | Look for a way to add HTML, CSS or a script | None exists | ☐ |
| C5 | Make a new Page. "No role is chosen. After Publish, nobody can open this Page." shows; under **Who can open this Page** tick the roles, and it goes away. Fill **Arabic title** and **English title**. Add a KPI and a chart, and fill **Entity**, **Aggregate**, **Value field** and **Group by**; **Columns**, **Sort** and **Filters** are typed as a JSON list, for example `[{"field":"status","op":"eq","value":"pending"}]`. Publish; open the Page in the Runtime from the menu | The link shows the title in the chosen language. The card value; the chart in Arabic, axis on the right. A broken list shows a message and blocks **Save Draft** | ☐ |
| C6 | Press **Refresh** on the card | Only that card updates | ☐ |
| C7 | As a user without the Page's role | No menu link; its address gives 404 | ☐ |
| C8 | On a Page with a Grid, set **Filters** to `[{"field":"amount","op":"gte","value":1000}]` (a number field of your Entity), publish and open it. Then remove `"value":1000` from the filter, publish and open it again | First only the rows from 1000 up, also in the CSV. Then "Could not load the grid." and no rows | ☐ |

## D. Themes, menu and domains (#105, #106)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | Open the Theme editor; upload a PNG logo; change palette, font and mode; choose the top bar layout; publish | "Draft saved." once, above the save bar; contrast ratios shown, all at AA or better | ☐ |
| D2 | Open https://<slug>.dev.localhost:5235/ | Goes to the landing page, with the new logo, colours and font; Forms use them too | ☐ |
| D3 | Try an SVG logo | Rejected | ☐ |
| D4 | As Sara, open the Domains screen; add a test domain (README has one for this machine) | Listed with its certificate reference | ☐ |
| D5 | Open the custom domain after logging in on the normal address | Logged in through SSO, no password asked | ☐ |
| D6 | Add the same domain again; then remove it | "Already taken"; after removal it no longer serves the Application | ☐ |

## E. Storage switch and Reporting Views (#100, #117)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | As the Reviewer, approve the switch of a Record Store Entity to Managed Table; as Sara, start it | States move: Backfilling, DualWrite, then Cut over | ☐ |
| E2 | Open the records before and after | The same records | ☐ |
| E3 | Try to switch back | Not offered | ☐ |
| E4 | As a user with the Reporting View's role, open /api/reporting/views/<key> | Only the fields that role may read | ☐ |
| E5 | As a user without the role | 403 | ☐ |

## F. Telerik reports and the full demo (#118, #107)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| F1 | As Amira, open the Report designer | It loads with no outside request; the layout saves | ☐ |
| F2 | Publish Release 1; open `/pages/landing` on the Application's own address. Reporting View and Report have no link yet (#502): type `/studio/<slug>/ReportingView/<key>` and `/studio/<slug>/Report/<key>` | Grid, KPI, chart and the Telerik Report | ☐ |
| F3 | Press **Preview**, **Export PDF** and **Export Excel**; switch Arabic and English | Downloads; direction follows the language | ☐ |
| F4 | Block the internet and reload | Still renders | ☐ |
| F5 | As Mona, open a Page her role may read whose Grid also defines `status`; then open `/pages/landing`, which filters on `status` and is not granted to her | The first Grid has no `status` column. `landing` is not found: a filter on a field she may not read is refused, so she gets her own Page | ☐ |
| F6 | As Amira, add an optional field and publish Release 2. On **Releases** press **Rollback** at Release 1, enter a reason and press **Roll back** | Old records still show; only Releases 1 and 2 exist | ☐ |
| F7 | As Sara (Admin) create Application `demo`; open the Studio on https://dev.localhost:5235, open a Workflow link for `demo` and log in to Elsa Studio (#363) | Elsa Studio opens on https://demo.dev.localhost:5237 after the Keycloak login; no "Invalid parameter: redirect_uri" | ☐ |

## G. Master-detail and Outcome Comments (#377 to #382)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| G1 | As Amira, add to an Entity `Invoice` a Detail List `lines` (sub-fields `item` text, `amount` decimal required; max rows 50) and a computed `total` = `sum(lines.amount)`; publish | Published; the designer shows the list and its sub-fields | ☐ |
| G2 | Remove the `amount` sub-field and publish | Rejected, naming `lines.amount` | ☐ |
| G3 | Build a Form with a Data Grid bound to `lines`; add three rows, leave one `amount` empty, submit | Error on that row's amount cell only; nothing saved | ☐ |
| G4 | Fill the row, submit; open the record page | One record, three lines in a table, total correct; Arabic shows the table right to left | ☐ |
| G5 | Edit one line and remove one; open History | One new revision: one row changed, one row removed | ☐ |
| G6 | As Mona (no read on `lines.amount`) open the record and the records Endpoint | The amount column is absent in both | ☐ |
| G7 | Use only the keyboard to add, move and remove a row | Works; a screen reader names each cell by column and row | ☐ |
| G8 | In Elsa Studio set a Human Task's comment-required outcomes to Return and Reject; publish; as the assignee choose Reject with no comment | Refused: a comment is required; the task stays open | ☐ |
| G9 | Choose Return with the comment "Wrong amount" | The task goes back to the earlier step; its assignee and the record page history show the comment | ☐ |

## Known limits: do not report these

- Production servers, backups and failover come in Phase 6 (checkpoint 9).
- #513: the Report designer says "Draft saved." as soon as you press Save, even if the save then fails. Reload to check.

## If a step fails

Send the step number (for example "B5") and a screenshot.
