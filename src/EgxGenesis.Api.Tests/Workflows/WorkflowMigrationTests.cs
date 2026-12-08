using EgxGenesis.Worker;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#154: the role name is spliced into GRANT (it can't be a bind parameter), so
/// anything but a plain identifier is refused before the database is touched.</summary>
public sealed class WorkflowMigrationTests
{
    [Theory]
    [InlineData("egx_workflows; DROP SCHEMA quartz")]
    [InlineData("\"Quoted\"")]
    [InlineData("")]
    public async Task An_invalid_runtime_role_is_refused(string role)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => WorkerHost.MigrateWorkflowsAsync(
        [
            "--Workflows:ConnectionString=Host=127.0.0.1;Port=1;Username=nobody;Database=none",
            $"--Workflows:RuntimeRole={role}",
        ]));
    }
}
