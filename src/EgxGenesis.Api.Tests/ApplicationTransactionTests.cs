using EgxGenesis.Api.Tests;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

[Collection("Postgres")]
public sealed class ApplicationTransactionTests(AuditTransactionFixture db) : IClassFixture<AuditTransactionFixture>
{
    [Fact]
    public async Task Role_switch_per_call()
    {
        var applicationId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        await using var scope = await ApplicationScope.BeginAsync(
            db.ConnectionStringFor("app"), "egx_records", applicationId, null, PartnerScope.Internal);

        await InsertRecordAsync();
        await using (var savepoint = new NpgsqlCommand("SAVEPOINT before_missing_role", scope.Connection, scope.Transaction))
            await savepoint.ExecuteNonQueryAsync();
        var early = await Assert.ThrowsAsync<PostgresException>(() => InsertTaskAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, early.SqlState);
        await using (var rollback = new NpgsqlCommand("ROLLBACK TO SAVEPOINT before_missing_role", scope.Connection, scope.Transaction))
            await rollback.ExecuteNonQueryAsync();

        scope.SetRole("egx_workflows");
        await InsertTaskAsync();

        var seq = await Audit(db.ConnectionStringFor("app")).RecordAsync(
            scope.Connection, scope.Transaction,
            new AuditEvent("task.completed", "user-1", new Dictionary<string, string?> { ["application"] = "hr" }));
        await scope.Transaction.CommitAsync();

        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE id = $1", recordId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM workflows.human_tasks WHERE id = $1", taskId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE seq = $1", seq));

        async Task InsertRecordAsync()
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO records.business_records (id, application_id, data) VALUES ($1, $2, '{}'::jsonb)",
                scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(recordId);
            cmd.Parameters.AddWithValue(applicationId);
            await cmd.ExecuteNonQueryAsync();
        }

        async Task InsertTaskAsync()
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO workflows.human_tasks (id, application_id, name) VALUES ($1, $2, 'Approve')",
                scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(taskId);
            cmd.Parameters.AddWithValue(applicationId);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Missing_role_fails_closed()
    {
        var applicationId = Guid.NewGuid();
        await using (var scope = await ApplicationScope.BeginAsync(
            db.ConnectionStringFor("app"), "egx_records", applicationId, null, PartnerScope.Internal))
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO workflows.human_tasks (id, application_id, name) VALUES ($1, $2, 'Approve')",
                scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(Guid.NewGuid());
            cmd.Parameters.AddWithValue(applicationId);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await scope.Transaction.RollbackAsync();
        }

        await using var invalid = await ApplicationScope.BeginAsync(
            db.ConnectionStringFor("app"), "egx_records", null, null, PartnerScope.Internal);
        foreach (var role in new[] { "egx_audit", "egx_migrator", "PUBLIC", "records", "egx_records; DROP SCHEMA audit CASCADE" })
        {
            Assert.Throws<ArgumentException>(() => invalid.SetRole(role));
        }
        await invalid.Transaction.RollbackAsync();
    }

    private static IAudit Audit(string connectionString) => new ServiceCollection()
        .AddAuditModule(_ => connectionString)
        .BuildServiceProvider()
        .GetRequiredService<IAudit>();

    private async Task<T> AdminScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
