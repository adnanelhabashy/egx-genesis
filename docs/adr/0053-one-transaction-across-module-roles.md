---
status: accepted
---

# One transaction across module roles for actions, records and audit

A privileged action, its Business Record change, its Human Task completion and its audit row commit in one PostgreSQL transaction. Each module keeps its own schema and its own database role; the platform reaches them through one login that switches role per module call.

## Decision

- One login, `egx_app`: `LOGIN NOINHERIT NOBYPASSRLS`, a member of every module role except audit (`egx_applications`, `egx_access`, `egx_records`, `egx_workflows`, `egx_rules`, `egx_integrations`, `egx_endpoints`), each granted with `INHERIT FALSE, SET TRUE`. Never a member of `egx_audit` or `egx_migrator`.
- Each module call runs under `SET LOCAL ROLE <module>`; the setting lasts to `COMMIT`, so the caller sets its own role before every call and does not rely on a previous one.
- Audit is reached only through `audit.append(text,text,jsonb)`, a `SECURITY DEFINER` function owned by `egx_migrator` with `SET search_path = pg_catalog`, `EXECUTE` revoked from `PUBLIC` and granted to those module roles. The actor comes from the authenticated principal, never from request data.
- `chain_insert` takes the advisory lock, then sets `occurred_at := clock_timestamp()`. Append is the last statement before `COMMIT`; callers set `lock_timeout` (2 s).
- The audit schema is owned by `egx_migrator`; the audit writer cannot drop, alter or read its table.

## Consequence and exception

ADR-0001 requires per-module separation enforced mechanically. It is kept: no module role can reach another module's tables, and the login holds no inheritance. The weaker point is that a session that can become several roles can switch between them; injected SQL could switch role. Parameterized SQL is the defence. This is accepted for one-commit correctness and recorded here.

Alternative designs were rejected: one `SECURITY DEFINER` function per module call (logic in the database), an INSERT-only audit grant to every module role (loses the single append path), a transactional outbox per module (loses action-time atomicity).

## Proven by

PostgreSQL 19 role and `SET ROLE` behaviour; the grant matrix and the audit lock are tested in #220 and #181.
