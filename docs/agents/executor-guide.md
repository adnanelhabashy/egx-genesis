# Executor guide

Read this once. Then follow the issue, not the repository.

1. `git fetch origin && git switch -c <issue>-<short-slug> origin/main`. Work in that worktree. Bring the CodeGraph index up to date (see [CodeGraph](#codegraph)).
2. For every id on the issue's **Blocked by** line, confirm its GitHub issue is closed (`gh issue view <id>`). Any open blocker: stop and comment.
3. Open only the files under **Open these files** plus what the compiler points to. Read and find code with CodeGraph first, not grep.
4. Run the issue's **First failing test**. See it fail for the reason the issue names. If it fails for another reason, fix that first.
5. Write the smallest code that makes that test pass. Run only the issue's filter, never the whole suite.
6. Commit. Repeat step 4 for the next numbered step.
7. The **Tests to write** table is the agreed list of seams. Add a test only if a step has none.
8. Two failed attempts at the same failure: use skill `diagnosing-bugs`; still failing, stop and comment on the issue with the exact error.
9. Before the PR: the issue's filter, `scripts/test.sh` once, skill `code-review`. PR title ends `(fixes #N)`.
10. CI green. Never merge, never push to `main`, never weaken or delete a test to pass.

## CI runs on the owner's PC

The repository is private, so GitHub-hosted CI minutes are limited. CI runs on two self-hosted runners on the owner's PC (`deploy/ci-runner/compose.yml`, `scripts/ci-runner.sh`). Each runner has its own Docker engine, so CI never touches the shared dev containers.

- A job that stays **Queued** means the runners are off. Ask the lead; do not re-run it in a loop.
- Never start, stop or change the runners, and never change `runs-on` or the `CI_RUNS_ON` repository variable.
- Push only when a step is done and its filter passes locally. Each push runs the whole CI.

## CodeGraph

CodeGraph is an index of every symbol, caller and file. It answers "where is X", "who calls X" and "what breaks if I change X" in one call. Use it for the whole issue, not only at the start.

- **Start:** if the worktree has a `.codegraph/` folder, run `codegraph sync`. If not, run `codegraph init -y`. The folder is excluded in `.git/info/exclude`; never commit it.
- **Before you read or edit code:** `codegraph explore "<symbols or question>"` returns the line-numbered source of the matching symbols and the calls between them. If your agent has the `codegraph_explore` tool, use it; it gives the same output. Use grep and plain reads only for what CodeGraph does not index (SQL, JSON, Markdown, YAML) or when it finds nothing.
- **Before you change a public method, interface or record:** run `codegraph callers <symbol>` and `codegraph impact <symbol>`. Update every caller and test fake in the same PR (see the fakes trap below).
- **After each commit:** run `codegraph sync`, so the next query sees your changes.
- If CodeGraph is not installed or a command fails, say so once in the PR and go on with grep.

## Skills

Matt skills load by name through the skill tool: `implement`, `tdd`, `code-review`, `codebase-design`, `diagnosing-bugs`, `prototype`, `domain-modeling`, `research`.

An ECC skill is the file `~/.claude/skills/<name>/SKILL.md`; an ECC reviewer is `~/.claude/agents/<name>.md` or, if absent, the newest `~/.claude/plugins/**/agents/<name>.md`. Read the file and apply it to your own diff. If this agent has the skill or agent by name, call it instead. If the file does not exist, go on without it.

**Always on, for every issue:** skill `ponytail` (level full: the smallest complete change; no abstraction, option or "for later" code the issue does not ask for) and skill `karpathy-guidelines` (state assumptions, make surgical changes, define how each step is verified). Load them by name; if your agent cannot, read `~/.claude/skills/karpathy-guidelines/SKILL.md` and the newest `~/.claude/plugins/cache/ponytail/ponytail/*/skills/ponytail/SKILL.md`. They never cut tests, validation, security or anything the issue asks for.

The issue and `AGENTS.md` win over any skill. Example: no 80% coverage target; the issue's test table is the agreement.

## Traps

- Use `127.0.0.1`, never `localhost`, in compose, tests and health checks (`deploy/compose.yml`).
- Every app-owned table has `application_id`, `ENABLE`/`FORCE ROW LEVEL SECURITY` and a grants block (`docker/postgres/migrations/001_shared_tables.sql`).
- A new migration is the next free number under `docker/postgres/migrations/`; no role, database, extension, schema or `SET ROLE` statement (#221).
- Every query goes through `ApplicationScope.RunAsync` (`src/EgxGenesis.Persistence/ApplicationScope.cs`).
- Errors are Problem Details; copy `Results.ValidationProblem` in `src/EgxGenesis.Api/RecordsEndpoints.cs` or the 403 JSON in `src/EgxGenesis.Api/TaskInboxEndpoints.cs`.
- CSRF applies to cookie routes (`src/EgxGenesis.Api/Auth/CsrfMiddleware.cs`); the dispatcher accepts bearer only.
- The API has no Elsa engine; only the worker registers `AddWorkflowEngine` (`src/EgxGenesis.Worker/WorkerHost.cs`). The API reserves rows.
- The audit row commits in the same transaction as the action (#220); never a second connection.
- Every screen and message is Arabic and English (`web/src/i18n/strings.ts`, #180).
- A new package needs a row in `docs/dependency-register.md` with version and licence.
- CI runs only the Node tests that are named: add a new `scripts/tests/*.test.mjs` file to `scripts/test.sh` and `.github/workflows/ci.yml`.
- A slow test is marked `[Trait("Suite","All")]`; the fast filter excludes it (`scripts/test.sh`, #151).
- Deny by default (#190): every mapped endpoint needs a session unless it is on the allowlist in `EndpointAuthorizationTests`. A new public route goes on that list with a reason. A middleware that answers requests itself (no endpoint) gets no authorization check: give it its own.
- Never run `docker compose up` from a second worktree while tests run elsewhere: it recreates the shared containers. `scripts/test.sh` and `scripts/try-it.sh` use `--no-recreate`. Never run `scripts/smoke.sh` on a machine you share; it deletes the volumes.
- Interfaces with test fakes: changing `IWorkflows` breaks `CrashAfterOpenWorkflows` in `src/EgxGenesis.Api.Tests/Workflows/TwoHostElsaWorker.cs`; positional records such as `HumanTaskInfo` break their `new(...)` in tests. Update them in the same PR.
- No secret, token or real hostname in git; `scripts/scan-secrets.sh` runs in CI.
