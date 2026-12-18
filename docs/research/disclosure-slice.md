# P53 result: Thin Disclosure slice end to end on two hosts, offline

Research doc for issue #53 (spec §6 Phase 0 "Work"). Composes the proven gates into one
thin Disclosure flow: Preparer → Company Approver → EGX Examiner L1 → EGX Examiner L2,
completed once through Forms and once through Step Endpoints, on two hosts with outbound
internet blocked. **Verdict: PASS.** Code: `src/EgxGenesis.Api.Tests/Spikes/Disclosure/`
(worker, store, outbox, harness) and `DisclosureSliceTests.cs` (both deleted when #75
replaced the spike with the browser proof in `web/tests/disclosure-flow.mjs`).

## 1. What was built

A spike harness, not the product. One throwaway PostgreSQL database per run holds the
Application-scoped tables (`application_id` on every app-owned row): Disclosures, Human
Task rows, the resume outbox, immutable Form Submission snapshots, membership stub, hashed
Personal API Tokens, Step Endpoint idempotency records and a step-execution event log.
Each "host" is a real worker process (`EGX_DISCLOSURE_WORKER=1` selects it in the shared
spike-worker assembly) owning its Elsa services, distributed lock and caches, plus a thin
Runtime API: Forms submissions (`/apps/disclosure/forms/...` with an `X-Acting-User`
header standing in for the BFF session), Step Endpoints (`/api/runtime/disclosure/v1/...`
with bearer tokens and `Idempotency-Key`), a status route and an outbound canary. A
background outbox worker on each host claims batches with `FOR UPDATE SKIP LOCKED` and
resumes the Workflow inline through `IWorkflowResumer` (gate P1), letting Elsa alone
advance the graph. Outbound internet is blocked by pointing `HTTP(S)_PROXY`/`ALL_PROXY` at
a closed loopback port; the canary route proves from inside each host that outbound HTTP
fails.

## 2. Acceptance criteria → evidence

| Criterion | Test | Result |
|---|---|---|
| Preparer → Company Approver → Examiner L1 → L2 completes via Forms | `Preparer_to_Examiner_L2_completes_via_forms_on_two_hosts` | PASS — four form submissions alternating hosts; one recorded execution per step in order; four immutable Form Submission snapshots |
| Same flow completes via Step Endpoints | `The_same_flow_completes_via_step_endpoints_on_two_hosts` | PASS — start Endpoint plus three approve Endpoints with role-bound tokens; same recorded chain |
| Runs on two hosts with outbound internet blocked | `Outbound_internet_is_blocked_on_both_hosts` + `DisclosureFailoverTests.The_disclosure_continues_on_host_b_when_host_a_dies` (own fixture) + every other test running under the block | PASS — both hosts' canaries report the block; after host A is killed mid-flow, host B serves the remaining steps and executes the finish; all 7 tests run with the proxy block in force |
| (Negative, deny-by-default) | `Step_endpoints_deny_by_default_and_never_skip_steps` | PASS — no/foreign token → 401, wrong Application Role → 403, out-of-order step → 409, missing `Idempotency-Key` → 400 |
| (Negative, idempotency) | `Step_endpoints_are_idempotent_and_a_retry_never_acts_twice` | PASS — same key + payload replays the byte-identical stored response with no second action; same key + different payload → 422; new key on a completed step → 409; retried start creates no second Disclosure |
| (Shared validators) | `The_form_and_its_step_endpoint_share_the_same_server_side_validation` | PASS — identical 422s for a negative amount and a blank title on both paths, nothing stored |

## 3. Findings that change the design notes

- **`jsonb` must not store replayed idempotency responses.** PostgreSQL normalizes `jsonb`
  (whitespace, key order), so a replayed response came back byte-different from the first
  response. The stored response is now a `text` column returned verbatim. Phase 4
  (ADR-0008) should do the same; gate P8's spike compared relaxed shapes only.
- **Claim-then-resume must not hold the claim transaction during the resume.** The first
  outbox design claimed rows and resumed inside one transaction; the Workflow's own finish
  write then waited on its outbox row lock (cross-connection self-deadlock). The claim now
  commits before resuming, with a `Claimed` state, a 5-second staleness reclaim for hosts
  that died mid-pass, and gate P1's reconcile rule (finished instance + no bookmark ⇒
  acknowledge) for unconfirmed resumes.
- **Npgsql: never commit while a data reader is open** (`NpgsqlOperationInProgressException`).
  Drain and dispose the reader before `CommitAsync`. The batch claim hit this.
- **`IWorkflowResumer.ResumeAsync` runs the resumed Workflow inline on the calling thread**
  (already shown in gate P1) — convenient here: the next step's task row exists when the
  outbox pass returns.
- **Bookmark lookup needs no bookmark ids in Application tables.** The poller resolves the
  instance's single active bookmark via `IBookmarkStore` (`FindManyAsync` by workflow
  instance); consumed bookmarks no longer appear. Step Endpoints therefore never expose or
  store Elsa bookmark ids (ADR-0030) and the Application schema stays Elsa-free except the
  instance id.

## 4. Limits of the proof (handed to Phase 1+ issues)

- Only the `Approve` outcome exists; Return/Reject, claim semantics and the Distinct-Actor
  Rule (ADR-0049) are Phase 2 scope (#66–#68).
- The Workflow start commits before the instance id is written back; a crash between leaves
  a `WithPreparer` Disclosure with no instance. Reconcile belongs to Phase 2 (#66).
- The internet block is simulated at HTTP-proxy level (ADR-0010's "outbound HTTP is
  allowlisted"); firewall/egress enforcement is deployment configuration (Phase 6).
- Forms submissions carry no idempotency key; form double-submit protection is Phase 3
  Submission semantics (ADR-0029). Step Endpoints are idempotent as ADR-0030 requires.
- Authorization is a membership stub with hashed tokens; Keycloak OIDC and real permission
  evaluation are P2 (gate) and Phase 1/2.
