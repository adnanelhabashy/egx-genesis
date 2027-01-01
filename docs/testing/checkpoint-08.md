# Checkpoint 8: after #107 (end of Phase 5)

> **Walked in a browser on 2026-12-31, not passed yet.** Claude walked every step that can be reached, on this machine with the real stack (Chromium driven by a script). 29 steps pass, 4 pass only in part or cannot be done, and 13 wait for other work. No person has walked it yet.
>
> **Pass:** A1, B3 to B6, C1 to C8, D1 to D3, E1 to E5, F5 to F7, G2, G3, G7 to G9. A1, C2, C5, D2, G2, G3 and G8 failed at first; #524 fixed them, and each was walked again after its fix.
>
> **Pass in part, or cannot be done (#529):**
>
> | Step | What is missing |
> |---|---|
> | A5 | The Studio could not retire a field or copy one; #539 adds both. Not walked again yet |
> | B1 | Right-to-left and paging work, but headers hold one language only |
> | B2 | Sorting works; the search box was missing and is added by #538. Not walked again yet |
> | G1 | The Detail List works; the Rule editor cannot build `sum(lines.amount)` |
>
> **Waiting for other work:**
>
> | Steps | Waiting for |
> |---|---|
> | A2 to A4 | #183 references between Entities (open) |
> | D4 to D6 | #106 custom domains (open) |
> | G4 to G6 (record page, history, Endpoint) | #379 (open) |
> | F1, F3, F4 and the Report in F2 | A machine with the Telerik mirror and licence. Automated tests never checked that a Report displays (AC-20) |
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
| A5 | In the Data Model designer press **Rename** on a published field and type the new name; publish. Then use the new name in the Form, give your role access to it, and publish again | The first Publish is refused while the live Form uses the old name, and says which Form. After the fix, old records show their value under the new name | ☐ |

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
| E1 | As Amira, open a Record Store Entity's Data Model. Under **Storage Mode switch** press **Request switch** and confirm. As the Reviewer, press **Approve switch** there. As Sara, open the Admin area, **Manage** on the Application, **Open switch** under **Storage Mode switches**, then **Start switch** and, when the state is **Dual-write**, **Cut over to Managed Table** | The badge moves from **Requested** to **Approved**; the Admin state moves to **Dual-write**, then **Done** | ☐ |
| E2 | Open the records before and after | The same records | ☐ |
| E3 | Open the Data Model again and try to switch back | "The switch is finished. This Entity is now a Managed Table." and no button | ☐ |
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
| G2 | Remove the `amount` sub-field and publish | "Publish failed: lines.amount is not additive: removed (ADR-0018)." | ☐ |
| G3 | Build a Form with the key `main` and a Data Grid bound to `lines` (it shows on the Runtime home). In the roles editor give your role **Read** and **Write** on `lines`, `lines.item` and `lines.amount`; publish. Add three rows; in one, type an `amount` and clear it | "amount is required" on that row's cell only; **Submit** is off, so nothing is saved | ☐ |
| G4 | Fill the row, submit; open the record page | One record, three lines in a table, total correct; Arabic shows the table right to left | ☐ |
| G5 | Edit one line and remove one; open History | One new revision: one row changed, one row removed | ☐ |
| G6 | As Mona (no read on `lines.amount`) open the record and the records Endpoint | The amount column is absent in both | ☐ |
| G7 | Use only the keyboard to add, move and remove a row | Works; a screen reader names each cell by column and row | ☐ |
| G8 | In Elsa Studio set a Human Task's **Comment required outcomes** to its Return and Reject outcomes (type each name and press Enter); publish; as the assignee choose Reject with no comment | "A comment is required for this outcome."; the task stays open | ☐ |
| G9 | Choose Return with the comment "Wrong amount" | The task goes back to the earlier step; its assignee and the record page history show the comment | ☐ |

## Known limits: do not report these

- Production servers, backups and failover come in Phase 6 (checkpoint 9).
- #513: the Report designer says "Draft saved." as soon as you press Save, even if the save then fails. Reload to check.
- #518 and #522: known gaps in the storage switch.
- A Workflow where every step has an incoming arrow (send-back loops) needs a **Start** activity, connected to its first step. Without it Publish is refused and says so (#526).
- #527: Review does not list a change made only in Elsa Studio.
- #528: an attachment left empty stops a Workflow start. Choose a file.
- #529 and #530: missing Studio features, and small display problems found in the walk.

## If a step fails

Send the step number (for example "B5") and a screenshot.
