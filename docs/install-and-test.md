# Install and test EGX Genesis on a new machine

For developers and testers. Every password here is a public throwaway value: **never use this setup for a live system** (that is `deploy/` and [deployment.md](deployment.md)).

## 1. Before you start

| Need | Notes |
|---|---|
| Windows with Git Bash, or Linux | Run all commands in Git Bash / a shell |
| Docker with `docker compose`, running | Give it at least 10 GB of memory. The machine should have 16 GB |
| .NET 10 SDK | |
| Node.js 24 | |
| About 20 GB free disk, and internet on the first run | Container images, packages, the Arabic OCR model, virus signatures |

These ports must be free: 1025, 3310, 5235, 5237, 5238, 5432, 8001, 8025, 8080, 8333, 8888, 9333.

## 2. Install (once)

```bash
git clone https://github.com/adnanelhabashy/egx-genesis.git
cd egx-genesis
```

Then one of these:

```bash
scripts/install.sh --data /path/to/egx-data-bundle.tar   # with the sender's test data
scripts/install.sh                                       # a fresh system, built-in test data only
```

Say **Yes** if Windows asks to trust the certificate. The first run takes a while. When it prints **Ready**, the system is up.

The data bundle is a private file that the sender gives you. It is not in Git. It holds their test applications, workflows, users, documents and keys. `--data` only works on a machine that has no EGX Genesis data yet.

## 3. Every day

```bash
scripts/start-all.sh     # start; Ctrl+C stops the Genesis apps
docker compose stop      # also stop the containers, to free memory
```

After `git pull`, run `scripts/start-all.sh` again. It rebuilds and updates the database.

## 4. Addresses

| What | Address |
|---|---|
| Genesis Studio (design) | https://dev.localhost:5235/studio.html |
| Admin area | https://dev.localhost:5235/admin/partners |
| HR application | https://hr.dev.localhost:5235/ |
| Disclosure application (bundle only) | https://disclosure.dev.localhost:5235/runtime.html |
| Workflow designer (Elsa Studio) | https://hr.dev.localhost:5237/workflows/definitions |
| Genesis Documents (Mayan) | http://127.0.0.1:8001/ |
| Test mail inbox | http://127.0.0.1:8025/ |
| Keycloak admin (`admin` / `admin-dev-only`) | http://127.0.0.1:8080/ |

## 5. Users

Use one private browser window per person.

| Login | Password | Who | Available |
|---|---|---|---|
| `sara.adel` | `sara-dev-only` | Platform Admin, may Publish; administrator in Genesis Documents | always |
| `amira.hassan` | `amira-dev-only` | Creator | always |
| `ahmed.mahmoud` | `ahmed-dev-only` | Amira's manager | always |
| `examiner.one` | `examiner1-dev-only` | Mona, Examiner L1 | bundle only |
| `examiner.two` | `examiner2-dev-only` | Tarek, Examiner L2 | bundle only |
| `supervisor.one` | `supervisor-dev-only` | Laila, Supervisor | bundle only |
| Partner Administrator, Preparer, Company Approver | you set it, plus OTP | Partner users | you invite them (section 7) |

A Genesis Documents administrator can read every file, including files that belong to Genesis records. That is acceptable on a test machine only.

## 6. The screens

- **Genesis**: Studio (Forms, Pages, Grids, Data Model, Workflows, Publish), Review, Admin (Partners, Memberships, Email designer), and each Application's own pages with its Task Inbox. Arabic and English.
- **Genesis Documents**: Mayan with the Genesis look (teal, white sidebar, matching icons, Arabic and English, light and dark). Change language and theme from the user menu at the top. The look lives in `docker/mayan/overlay`; after editing it run `docker compose -f compose.yml -f docker/compose.local.yml up -d --force-recreate mayan`.

## 7. Test: one Disclosure, every person

Needs the data bundle. Do the steps in order. If a screen differs from "You should see", note the person, the step and the exact message. **This flow has not yet been run end to end**, so failures are possible.

### A. Create the Partner and its users

1. As Sara, open https://dev.localhost:5235/admin/partners. Type a company name and an email for its first Partner Administrator (for example `admin-a@example.test`). Press **Create Partner**.
2. In the test mail inbox, open "Update Your Account", press the link, set a password, scan the QR code with an authenticator app, and type your name.
3. Log in at https://dev.localhost:5235 as that Partner Administrator. Open the company page and invite a **Preparer** and a **Company Approver** with two different emails. Each completes their email as in step 2.
4. As Sara, open the `disclosure` Application in Admin and make both users Members.
5. As the Partner Administrator, grant the role `Preparer` to one and `CompanyApprover` to the other.

### B. Happy path

1. **Preparer**: open the Disclosure application, press **Submit disclosure**. Leave Title empty and press Submit: the Form must refuse. Then fill Title, Category, Reason, Amount, Fee estimate, Event date (today or earlier), Price sensitive, Summary (English and Arabic), one item, and upload a small PDF in each attachment field. Press **Submit**. You should see a Submission Receipt and status Submitted. A file may show "Quarantined" for a moment, then "Clean".
2. **Company Approver**: open "Company approval" in the Task Inbox. The submitted fields are read-only. Press **Approve**. The Preparer must not see this task.
3. **Mona**: open "Examiner L1". Type Examiner notes, upload evidence, press **Accept**.
4. **Tarek**: open "Examiner L2". Examiner notes and evidence must be hidden. Type a Decision note, upload a Decision letter, press **Accept**.
5. **Preparer**: the Disclosure shows Accepted and the Decision letter is readable. **Mona** should not be able to read the letter (known doubt: the role may allow it).

### C. Return and reject

- Company Approver presses **Return**: a comment is required. The Preparer gets "Correct disclosure" and submits again (the Amount field is read-only there; change the Reason). Repeat with Mona.
- Mona presses **Reject** with a comment: status Rejected, no more tasks.

### D. Rules

| Test | You should see |
|---|---|
| Preparer is also Company Approver and approves their own Disclosure | Refused |
| Mona tries to open the L2 task | Not visible |
| Leave Mona's task open about 6 minutes | Laila sees the escalation |
| Submit with empty Title | Refused |

### E. Reports

As Mona open https://disclosure.dev.localhost:5235/reports/examiner-queue; as the Preparer open `/reports/my-disclosures`. The Preparer is refused on the examiner report. Telerik reports need EGX's Telerik packages and licence.

## 8. More tests

- [Mayan attachments, signature steps and email approval](testing/manual-test-guide.md) (English and Arabic). For signing by email, the approver first sets up an authenticator app; the mail arrives in the test inbox.
- [Test checkpoints](testing/README.md): screen-by-screen guides for the rest of the platform.
- Quick Documents check: log in as Sara, upload an Arabic and an English PDF, search for a word from each.

## 9. Start over

This **permanently deletes all data** on this machine, including anything restored from a bundle:

```bash
docker compose down -v
rm -rf out/try-it
```

## 10. Send your own data to someone

Stop `start-all.sh`, then:

```bash
scripts/export-data.sh    # writes out/egx-data-bundle.tar
```

Send the file privately. It contains accounts, documents and keys.

## If something fails

- **Docker is not running**: start it and run the script again.
- **A port is in use**: close the program that uses it.
- **A Genesis app did not start**: read `out/try-it/*.log`.
- **Browser certificate warning**: run `dotnet dev-certs https --trust`, then restart the browser.
- **Slow or crashing containers**: give Docker more memory.
