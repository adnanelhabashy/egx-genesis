# Checkpoint 7: after #97 (end of Phase 4)

> **Draft, not yet run.** Written from the issues before the screens exist. When #97 merges, we walk every step in a browser, correct the button names and messages, and remove this note.

About 60 minutes. First do "Start the system" in the [README](README.md); this checkpoint also needs the test Oracle and OpenBao containers, and the README gets that command when #93 and #246 merge. It covers #86, #87, #89, #90, #91, #93 to #96, #159, #160, #186, #233 to #235, #244, #245, #246 and #247. You call the API from the **Swagger page** in the browser, with no other tool.

**Users:** Sara (Admin), a Creator, Preparer A (Partner, with OTP) and a user with no role.

## A. Publish an Endpoint and open its docs (#86)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| A1 | As the Creator, add an Endpoint `GET orders/{id}` (mode records) and publish | Published; no restart needed | ☐ |
| A2 | Open https://hr.dev.localhost:5235/api/runtime/hr/v1/docs without a token | 401 | ☐ |
| A3 | Create a token (section B), press **Authorize** on the docs page and paste it | Swagger UI, loaded with no internet, listing only Endpoints your role may call | ☐ |
| A4 | Call the Endpoint with `not-a-guid` | 404 `route_not_found`, with a correlation id | ☐ |
| A5 | Call a known path with the wrong method | 405 | ☐ |

## B. Personal API Tokens (#244, #245)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| B1 | Open /account/tokens after a login without MFA and press **Create** | "Multi-factor sign-in required"; no token made | ☐ |
| B2 | Log in with OTP; create token "ci", 90 days, scope records:read | The value shows once with a copy button | ☐ |
| B3 | Reload the page | The value is gone; the row shows created and expiry dates | ☐ |
| B4 | Disable the user in Keycloak; wait up to 5 minutes; call an Endpoint with the token | 401 | ☐ |
| B5 | Re-enable the user; then press **Revoke** and call again | 401 after revoke | ☐ |

## C. Do a Disclosure through the API (#90, #87, #91)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| C1 | In the docs page, call `POST /disclosures` with a new startId | 202 with the startId and a recordId | ☐ |
| C2 | Call the same start again with the same startId | The same answer; one record only | ☐ |
| C3 | Call `approve` on the task with outcome Accept, the revision and an `Idempotency-Key` | 200 with the next revision | ☐ |
| C4 | Repeat C3 exactly | The same answer replayed; the task does not move again | ☐ |
| C5 | Same key, different body | 422 | ☐ |
| C6 | An outcome the step does not allow; then an old revision | 400 with the allowed list; then 409 | ☐ |
| C7 | Preparer A's token on Company B's task | 404 | ☐ |
| C8 | Call an async Endpoint | 202 with an Execution id and status URL; the status URL shows Succeeded or Failed; another user gets 404 | ☐ |

## D. Service Identities (#89)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| D1 | As Sara, create a Service Identity and call a records Endpoint with its token before any grant | 403 `endpoint_not_granted` | ☐ |
| D2 | Grant it the Endpoint; call again | 200; the audit names the service, not a person | ☐ |
| D3 | Call a Step Endpoint with the service token | 403 `service_cannot_act_on_tasks` | ☐ |
| D4 | Revoke the grant; call again | 403 on the next call | ☐ |

## E. Data Sources and Data Operations (#246, #247, #93, #94)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| E1 | As Sara, open /admin/applications/<id>/data-sources and create an Oracle source with a secret | The row shows a `bao://…` reference, never the secret | ☐ |
| E2 | Press **Test** | ok, and "writes refused" for a read-only account | ☐ |
| E3 | Rotate the secret; Test again | Works, with no restart | ☐ |
| E4 | Mark the source production; Test | Refused: no test runs against production | ☐ |
| E5 | As the Creator, make a Data Operation with parameters; press Test | Rows and typed outputs | ☐ |
| E6 | Write SQL that joins text into the query | Rejected: parameters only | ☐ |
| E7 | A REST operation with a path `../admin`, or a host not in the allowlist | Refused; nothing reaches the target | ☐ |
| E8 | Add **Run Data Operation** to a Workflow and run it | Its outputs are Workflow variables | ☐ |

## F. Retries and Incidents (#95)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| F1 | Stop the target system; run a Workflow with a non-idempotent write | One Incident, "outcome uncertain"; it was not retried | ☐ |
| F2 | Open /admin/applications/hr/incidents | The Incident; no input, output or password values | ☐ |
| F3 | Press **Retry** with no reason | Refused; nothing changes | ☐ |
| F4 | Press **Resolve** with a reason | Closed; the Workflow goes on; audited | ☐ |

## G. Lookups in Forms (#233, #234, #235, #159, #160)

| # | Do this | You should see | Pass? |
|---|---|---|---|
| G1 | Open a Form with a Lookup select, in English then Arabic | Options in each language; Arabic right to left | ☐ |
| G2 | Choose a sector, then a company | The company list follows the sector | ☐ |
| G3 | Change the sector after choosing a company | The old company is cleared | ☐ |
| G4 | A type-ahead select: type one letter, then three | Nothing for one; results after three; after reload the chosen label shows | ☐ |
| G5 | Stop the Data Source; reload the Form within 5 minutes, then after | The last list, then "unavailable"; Submit is refused while the source is down | ☐ |

## Known limits: do not report these

- Managed Tables, Grids, Pages, Dashboards and reports come in Phase 5 (checkpoint 8).
- The Partner gateway (#96) runs only in the production-like setup; its rate limits are proved by the automated tests.

## If a step fails

Send the step number (for example "C4") and a screenshot.
