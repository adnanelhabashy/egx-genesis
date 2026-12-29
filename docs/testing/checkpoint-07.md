# Checkpoint 7: after #97 (end of Phase 4)

> **Passed on 2026-12-29.** At Hossam's request, Claude walked every step in a scripted browser and a terminal on `main` at b29e4ee ([results](#results-of-the-2026-12-29-run)).

About 45 minutes. It covers Endpoints and their docs page, Personal API Tokens, a Disclosure through the API, Data Sources, Incidents and Lookups.

## Prepare

1. Start the secret store, then the system. Leave the second command running and wait for **Ready**.

   ```bash
   docker compose --profile openbao up -d --wait --no-recreate openbao
   scripts/try-it.sh
   ```

2. In a second terminal, run the API demo. It takes 2 to 6 minutes and must end with **pass 11, fail 0**. It creates the Applications and users you need.

   ```bash
   EGX_BASE_URL=https://dev.localhost:5235 node --test web/tests/api-demo.mjs
   ```

3. Log in as Sara and open https://dev.localhost:5235/admin. The list has two new Applications, `apidemo-<run>` and `apidemo-script-<run>`. Note the `<run>` part and use it wherever you see `<run>` below. If the demo ran more than once, take the last one of each in the list.
4. Give yourself the test user's second factor (the demo made one that only it knows). Open http://127.0.0.1:8080/admin (`admin` / `admin-dev-only`), press **Manage realms** and choose **egx-genesis**, then **Users**, and search for `preparer.<run>@partner.example`.
   - **Credentials**: delete the **Otp** row (its **⋮** menu).
   - **Details**, **Required user actions**: add **Configure OTP**, then **Save**.

**Users:** Sara (`sara.adel` / `sara-dev-only`) in a normal window; the Preparer (`preparer.<run>@partner.example` / `preparer-dev-only`) in a private window. You need an authenticator app on your phone.

The demo's last test disables the Preparer for a moment. If API calls answer 401 right after the demo, wait 5 minutes.

## A. Personal API Tokens (#244, #245, #476, #483)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As the Preparer, open https://apidemo-script-`<run>`.dev.localhost:5235/account/tokens, log in and set up your authenticator app | The Personal API Tokens page | ☐ |
| A2 | Press **Create token**, enter a name, press **Create token** | "Multi-factor sign-in required."; no token. The login that sets up the app does not count | ☐ |
| A3 | Close the private window, open a new one and log in again | You are asked for a code | ☐ |
| A4 | Create a token named "ci", 90 days, with **both** scopes ticked | The token shows once, with a **Copy** button. Keep it for sections B and C | ☐ |
| A5 | Create a second token named "reader" with only **records:read** ticked | The token shows once. Keep it for steps C9 and C10. Each scope has a line saying what it allows | ☐ |
| A6 | Reload the page | The token values are gone; the rows show the created and expiry dates | ☐ |

## B. The API docs page (#86, #402)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | In a window with no login, open https://apidemo-script-`<run>`.dev.localhost:5235/api/runtime/apidemo-script-`<run>`/v1/docs | 401, no page | ☐ |
| B2 | Open the same address as the Preparer | The docs page with six Endpoints under `/disclosures` | ☐ |
| B3 | Press **Authorize**, paste the token, then open `GET /disclosures`, **Try it out**, **Execute** | 200 with a list | ☐ |
| B4 | Open `GET /disclosures/{id}` and call it with the id `not-a-guid` | 404 `route_not_found`, with a correlation id | ☐ |

Do not use the page for the `POST` Endpoints: they always answer 400 `missing_idempotency_key` (#484). Section C uses the terminal instead.

## C. A Disclosure through the API (#87, #90, #483)

Set these once in a terminal, in the project folder:

```bash
RUN=<run>
export EGX_BASE_URL=https://apidemo-script-$RUN.dev.localhost:5235 EGX_TOKEN='<your "ci" token>'
READER='<your "reader" token>'
API=$EGX_BASE_URL/api/runtime/apidemo-script-$RUN/v1
call() { curl -s -w '\nHTTP %{http_code}\n' -H "Authorization: Bearer $EGX_TOKEN" -H "Content-Type: application/json" "$@"; }
ID=$(uuidgen | tr 'A-Z' 'a-z')
```

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | `scripts/demo-api.sh` | Three lines `revision=…`, then `openapi=…` and `docs=…` | ☐ |
| C2 | `call -H "Idempotency-Key: s-$ID" -d "{\"startId\":\"$ID\",\"data\":{\"title\":\"By hand\",\"amount\":5}}" $API/disclosures` | 202 with a `startId` and a `recordId`. Then run `REC=<recordId>` | ☐ |
| C3 | Repeat C2 exactly | The same answer, the same `recordId` | ☐ |
| C4 | `call -H "Idempotency-Key: t-$ID" -d '{"revision":1,"outcome":"Submit","data":{}}' $API/disclosures/$REC/submit` | 200 with `"revision":2` (404 at first: wait a second and repeat) | ☐ |
| C5 | Repeat C4 exactly | The same answer; the step does not run twice | ☐ |
| C6 | C4 again, but change `"data":{}` to `"data":{"x":1}` | 422 `idempotency_key_reused` | ☐ |
| C7 | `call -H "Idempotency-Key: n-$ID" -d '{"revision":1,"outcome":"Nope","data":{}}' $API/disclosures/$REC/approve` | 400 `disallowed_outcome`, with the allowed list | ☐ |
| C8 | `call -H "Idempotency-Key: o-$ID" -d '{"revision":0,"outcome":"Accept","data":{}}' $API/disclosures/$REC/approve` | 409 `out_of_order` | ☐ |
| C9 | `EGX_TOKEN=$READER call $API/disclosures` | 200 with a list: the read-only token can read | ☐ |
| C10 | `EGX_TOKEN=$READER call -H "Idempotency-Key: r-$ID" -d "{\"startId\":\"$ID\",\"data\":{\"title\":\"No\",\"amount\":1}}" $API/disclosures` | 403 `insufficient_scope`, naming `records:write` | ☐ |
| C11 | On the tokens page press **Revoke** on "ci", then **Confirm revoke**; then `call $API/disclosures` | 401 | ☐ |

## D. Data Sources (#246)

As Sara, open https://dev.localhost:5235/admin, press **Manage** next to `apidemo-<run>`, then **Data Sources**.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | Look at the two sources `pg` and `faulty` | Secret references starting `bao://`; never a secret | ☐ |
| D2 | Add a source: key `mine`, a name, kind `postgres`, **Read only**, secret reference `bao://secret/data/applications/mine/mine`, allowed hosts `127.0.0.1:5432` | A new row | ☐ |
| D3 | In its row, enter the new secret `Host=127.0.0.1;Port=5432;Username=egx_app;Password=egx-app-dev-only;Database=egx_genesis_try` and press **Rotate secret** | "Secret rotated."; the value is not shown | ☐ |
| D4 | Press **Test** on that row | "The account can write but the source is read-only." This is correct: the test database account can write | ☐ |
| D5 | Add another source with **Production** ticked, and press **Test** | "A production source is not tested." | ☐ |

**Test** on `pg` says "The source is unreachable." although its Data Operation works. That is #485.

## E. Incidents (#95)

As Sara, open https://dev.localhost:5235/admin/applications/apidemo-`<run>`/incidents. The demo left one closed Incident. To make an open one, create a token as the Preparer on https://apidemo-`<run>`.dev.localhost:5235/account/tokens, with **records:write** ticked (tokens belong to one Application), and run:

```bash
ID=$(uuidgen | tr 'A-Z' 'a-z'); EGX_TOKEN='<the new token>'
call -H "Idempotency-Key: i-$ID" -d "{\"startId\":\"$ID\",\"data\":{\"title\":\"Incident\",\"amount\":1}}" \
  https://apidemo-$RUN.dev.localhost:5235/api/runtime/apidemo-$RUN/v1/incidents
```

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | Reload the Incidents page after a few seconds | A new **open** Incident: attempt 1, `outcome_uncertain`. It was not retried | ☐ |
| E2 | Read the row | No input, output or password values | ☐ |
| E3 | Leave **Reason** empty | **Retry**, **Cancel** and **Resolve** cannot be pressed | ☐ |
| E4 | Enter a reason and press **Resolve** | The Incident is closed | ☐ |

## F. Lookups in Forms (#233, #234, #235, #159, #160)

The demo does not create Lookups. They are ready on Hossam's machine in the Application `apidemo-my5q4jjf45e6`; on another machine, skip this section and say so.

First enter the database password again. The local secret store keeps secrets in memory only, so a restart of its container loses them, and the Form then says "Could not load the options." As Sara, open https://dev.localhost:5235/admin, press **Manage** next to `apidemo-my5q4jjf45e6`, then **Data Sources**. In the row `pg`, enter the new secret `egx-app-dev-only` and press **Rotate secret**.

Then open https://apidemo-my5q4jjf45e6.dev.localhost:5235/runtime.html and press **lookup-demo** under **Start**.

| # | Do this | You should see | Pass? |
|---|---|---|---|
| F1 | Choose the sector **Banks** | Company offers two banks | ☐ |
| F2 | Choose a company, then change the sector to **Building materials** | The company is cleared; the list now has two other companies | ☐ |
| F3 | Under **Search a company**, type `c`, then `cem` | "Type at least 3 characters to search."; then only Suez Cement | ☐ |
| F4 | Switch the language to Arabic and open the Form again | Options in Arabic, right to left | ☐ |

## Checked by automated tests only

These have no screen, or the demo has nothing to show them with:

- Service Identities (#89): creating one, granting and revoking an Endpoint, and refusing it on a step. There is only an Admin API, no screen.
- Asynchronous Endpoints and their status address (#91).
- Data Operations against Oracle, and the refusal of unsafe SQL, paths and hosts (#93, #94, #247).
- The Lookup cache and what happens when its source is down (#234).
- The Partner gateway and its rate limits (#96).

## Known problems: do not report these

- #484: the docs page cannot call start or step Endpoints.
- #493: in English, the arrow of a dropdown covers the first letters of the chosen value.
- #494: the action buttons of the Incidents and Data Sources tables can be outside the window; scroll the table sideways.
- #485: the Data Sources screen has no connection settings, and **Test** disagrees with Data Operations.

## If a step fails

Send the step number (for example "C4") and a screenshot.

## Results of the 2026-12-29 run

Walked with Playwright and zsh against `try-it.sh` on `main` at b29e4ee, one browser context per login, screenshots kept locally. The API demo ended with pass 11, fail 0. ✓ passed.

| Step | Result |
|---|---|
| Prepare 4 | ✓ in the Keycloak console. The console opens on another realm, so the guide now says how to choose egx-genesis |
| A1 to A6 | ✓ |
| B1 to B4 | ✓ |
| C1 to C11 | ✓ (C9 and C10 in zsh and bash). Right after the demo the token answered 401 until 5 minutes had passed, as the guide says |
| D1 to D5 | ✓ |
| E1 to E4 | ✓ (at 1400 px the action buttons are outside the table's visible part, #494) |
| F1 to F4 | ✓ after the `pg` secret was entered again: OpenBao had restarted and lost it, so the guide now starts with that step. In English the dropdown arrow covers the chosen value, #493 |
