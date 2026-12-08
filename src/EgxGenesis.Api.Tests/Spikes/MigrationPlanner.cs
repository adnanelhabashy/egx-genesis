using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes;

// P7 (spec §7, ADR-0009/0018): the hand-rolled migration planner skeleton recommended by
// docs/research/schema-migrations.md §1. The change set is closed, so the planner is a set of
// typed allowlisted operations, each mapping to one pre-reviewed DDL template with a known lock
// level. Anything outside the ADR-0018 allowlist throws AllowlistViolationException, so a
// destructive or table-rewriting change can never reach the database silently.
// shortcut: identifiers are spliced unquoted; Phase 5 must validate them against metadata and
// quote them (spec §15.4) before this leaves the spike.
public sealed class AllowlistViolationException : InvalidOperationException
{
    public AllowlistViolationException(string message) : base(message) { }
}

// One DDL step. InTransaction steps run with SET LOCAL lock_timeout and fail fast (55P03)
// instead of queueing behind user traffic. Non-transactional steps are single statements
// PostgreSQL forbids inside a transaction block (CREATE INDEX CONCURRENTLY); they get a
// session-scoped lock_timeout instead.
public sealed record PlanStep(string Description, string Sql, bool InTransaction);

public static class MigrationPlanner
{
    public const string LockTimeout = "2s";

    public static PlanStep AddOptionalField(string table, string column, string type) =>
        new($"add optional field {column}",
            $"ALTER TABLE {table} ADD COLUMN {column} {type}", InTransaction: true);

    // ADR-0018: a required field is allowed only with a Creator-provided constant default.
    // PostgreSQL 11+ stores the default in the metadata, so this never rewrites the table.
    public static PlanStep AddRequiredFieldWithDefault(
        string table, string column, string type, string constantDefault) =>
        new($"add required field {column} with default",
            $"ALTER TABLE {table} ADD COLUMN {column} {type} NOT NULL DEFAULT {constantDefault}",
            InTransaction: true);

    public static PlanStep MakeFieldOptional(string table, string column) =>
        new($"make field {column} optional",
            $"ALTER TABLE {table} ALTER COLUMN {column} DROP NOT NULL", InTransaction: true);

    // ADR-0018 + research/schema-migrations.md rule 4: only binary-coercible text widenings run
    // in place. Anything else (int -> bigint) rewrites the table and must go through
    // expand-and-contract (add new field, copy in batches, retire the old field) instead.
    public static PlanStep WidenTextType(string table, string column, int currentLength, int newLength)
    {
        if (newLength <= currentLength)
            throw new AllowlistViolationException(
                $"narrowing {table}.{column} from varchar({currentLength}) to varchar({newLength}) " +
                "is not in the allowlist; add a new field, copy, and retire the old one");
        return new($"widen field {column} to varchar({newLength})",
            $"ALTER TABLE {table} ALTER COLUMN {column} TYPE varchar({newLength})", InTransaction: true);
    }

    // Added NOT VALID: takes only a brief lock and skips validating existing rows. The
    // companion ValidateConstraint step scans as SHARE UPDATE EXCLUSIVE, which never
    // blocks reads or writes.
    public static PlanStep AddCheckConstraintNotValidated(
        string table, string name, string expression) =>
        new($"add check {name} not valid",
            $"ALTER TABLE {table} ADD CONSTRAINT {name} CHECK ({expression}) NOT VALID",
            InTransaction: true);

    public static PlanStep ValidateConstraint(string table, string name) =>
        new($"validate constraint {name}",
            $"ALTER TABLE {table} VALIDATE CONSTRAINT {name}", InTransaction: true);

    // Built CONCURRENTLY outside any transaction, so it never blocks INSERT/UPDATE/DELETE.
    public static PlanStep AddIndex(string table, string name, string column) =>
        new($"add index {name}",
            $"CREATE INDEX CONCURRENTLY {name} ON {table} ({column})", InTransaction: false);
}

public static class MigrationRunner
{
    public static async Task ExecuteAsync(NpgsqlConnection conn, PlanStep step)
    {
        if (step.InTransaction)
        {
            await using var tx = await conn.BeginTransactionAsync();
            await using (var timeout = new NpgsqlCommand(
                $"SET LOCAL lock_timeout = '{MigrationPlanner.LockTimeout}'", conn, tx))
            {
                await timeout.ExecuteNonQueryAsync();
            }
            await using var cmd = new NpgsqlCommand(step.Sql, conn, tx);
            await cmd.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        else
        {
            await using (var timeout = new NpgsqlCommand(
                $"SET lock_timeout = '{MigrationPlanner.LockTimeout}'", conn))
            {
                await timeout.ExecuteNonQueryAsync();
            }
            await using var cmd = new NpgsqlCommand(step.Sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
