using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using EgxGenesis.Reporting;
using EgxGenesis.Worker;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Reporting;

public sealed class ReportingFixture : IAsyncLifetime
{
    public static bool MirrorAvailable => Environment.GetEnvironmentVariable("TELERIK_MIRROR") is not null;

    private ServiceProvider provider = null!;

    public Guid HrId { get; private set; }
    public Guid AdminId { get; private set; }
    public IReports Reports { get; private set; } = null!;
    public IApplications Applications { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await MigrationRunner.ApplyAsync(PostgresTestSettings.DeployConnectionString);
        provider = new ServiceCollection()
            .AddAccessModule(_ => ModuleSchemaFixture.ConnectionStringFor("access"))
            .AddRecordsModule(_ => ModuleSchemaFixture.ConnectionStringFor("records"))
            .AddApplicationsModule(_ => ModuleSchemaFixture.ConnectionStringFor("applications"),
                _ => ModuleSchemaFixture.ConnectionStringFor("app"))
            .BuildServiceProvider();
        Applications = provider.GetRequiredService<IApplications>();
        HrId = (await Applications.FindBySlugAsync("hr"))!.Id;
        AdminId = Guid.NewGuid();
        var existing = await Applications.GetDraftAsync(HrId, new DefinitionKey(DefinitionKind.Report, "orders-raw"));
        await Applications.SaveDraftAsync(HrId, AdminId, DefinitionKind.Report, "orders-raw",
            """{"title":"Orders raw","view":"records.business_records","parameters":[],"layout":"<Report />"}""",
            existing?.Revision ?? 0);
        var changed = await Applications.GetChangedDraftsAsync(HrId);
        await Applications.PublishAsync(HrId, AdminId, "Admin", changed, []);

        var views = new ReportingViews(() => ModuleSchemaFixture.ConnectionStringFor("records"),
            provider.GetRequiredService<IAccess>(), ExecuteDdlAsync);
        Reports = new TelerikReportingAdapter(Applications, views,
            () => ModuleSchemaFixture.ConnectionStringFor("reporting"));
    }

    public Task DisposeAsync() => provider.DisposeAsync().AsTask();

    private static async Task<bool> ExecuteDdlAsync(ReportingViewDdlRequest request, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(request.Sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public static Task<string> AdminScalarAsync(string sql, params object[] args) =>
        QueryAsync<string>(sql, args);

    public static async Task<T> QueryAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    public static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
