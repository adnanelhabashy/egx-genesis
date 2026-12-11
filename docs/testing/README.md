# Test checkpoints

You test the running system every few issues, so nothing waits until the end.

1. The team finishes a group of issues.
2. Our automated tests run, and we do the same steps ourselves in a browser.
3. You get one short document here: how to start, what to click, what you should see.
4. If a step fails, it is fixed before the next group starts.

| Checkpoint | After | You can test |
|---|---|---|
| [1](checkpoint-01.md) | #190 | Login, Form Studio, Publish, Elsa Studio, no access without login |

The planned checkpoints 2 to 10 are in [`docs/plan/parallel-lanes.md`](../plan/parallel-lanes.md#test-checkpoints). A row is added here when its document is written. Some early Phase 2 issues change only the database, so a checkpoint comes when there is something to see.

## Start the system

You need Docker running, .NET 10, Node 24 and Git Bash. Once only, run `dotnet dev-certs https --trust`.

```bash
scripts/try-it.sh
```

Wait for **Ready** (1 to 3 minutes). Press Ctrl+C to stop. `scripts/try-it.sh --reset` starts with an empty test database. It has its own database, so the automated tests do not touch your data.

## Test users

| User | Password | Who |
|---|---|---|
| `amira.hassan` | `amira-dev-only` | Creator in the HR Application |
| `sara.adel` | `sara-dev-only` | Platform Admin, may Publish |

Use a normal window for Amira and a private (incognito) window for Sara, so both stay logged in. These are throwaway users on your own machine.
