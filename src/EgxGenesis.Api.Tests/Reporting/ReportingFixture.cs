using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using EgxGenesis.Reporting;
using EgxGenesis.Worker;
using MigrationRunner = EgxGenesis.Worker.MigrationRunner;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Reporting;

public sealed class ReportingFixture : IAsyncLifetime
{
    public static bool MirrorAvailable => Environment.GetEnvironmentVariable("TELERIK_MIRROR") is not null;

    private ServiceProvider provider = null!;

    public const string DefaultLayout =
        """
        <Report Width="6.5in" Name="OrdersByPartner">
          <Items>
            <DetailSection Name="detailSection">
              <Items>
                <TextBox Name="label" Left="0in" Top="0in" Width="3in" Height="0.3in" Value="=Fields.label" />
                <TextBox Name="amount" Left="3in" Top="0in" Width="2in" Height="0.3in" Value="=Fields.amount" />
              </Items>
            </DetailSection>
          </Items>
        </Report>
        """;

    public Guid HrId { get; private set; }
    public Guid AdminId { get; private set; }
    public IReports Reports { get; private set; } = null!;
    public IReportingViews Views { get; private set; } = null!;
    public IApplications Applications { get; private set; } = null!;
    public IRecords Records { get; private set; } = null!;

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
        Records = provider.GetRequiredService<IRecords>();
        HrId = (await Applications.FindBySlugAsync("hr"))!.Id;
        AdminId = Guid.NewGuid();
        await SaveDraftAsync(HrId, DefinitionKind.Report, "orders-raw",
            """{"title":"Orders raw","view":"records.business_records","parameters":[],"layout":"<Report />"}""");
        var changed = await Applications.GetChangedDraftsAsync(HrId);
        await Applications.PublishAsync(HrId, AdminId, "Admin", changed, []);

        Views = new ReportingViews(() => ModuleSchemaFixture.ConnectionStringFor("records"),
            provider.GetRequiredService<IAccess>(), ExecuteDdlAsync);
        Reports = new TelerikReportingAdapter(Applications, Views,
            () => ModuleSchemaFixture.ConnectionStringFor("reporting"), provider.GetRequiredService<IPartnerScope>());
    }

    public Task SaveDraftAsync(Guid applicationId, DefinitionKind kind, string key, string content) =>
        SaveDraftAsync(applicationId, AdminId, kind, key, content);

    public async Task SaveDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key, string content)
    {
        var existing = await Applications.GetDraftAsync(applicationId, new DefinitionKey(kind, key));
        await Applications.SaveDraftAsync(applicationId, actorId, kind, key, content, existing?.Revision ?? 0);
    }

    public async Task<(Guid ApplicationId, string Slug, string ViewName)> SeedReportAppAsync(
        string reportKey, bool withParameters = false)
    {
        var access = provider.GetRequiredService<IAccess>();
        var slug = "rep" + Guid.NewGuid().ToString("N")[..10];
        var app = (await Applications.CreateAsync(slug, "Report Test"))!;
        await access.DefineRoleAsync(app.Id, "reader");
        await access.GrantPermissionAsync(app.Id, "reader", "read", "Order", "amount");
        await access.GrantPermissionAsync(app.Id, "reader", "read", "Order", "label");
        await SaveDraftAsync(app.Id, DefinitionKind.DataModel, "Order",
            """{"fields":[{"name":"amount","type":"number"},{"name":"label","type":"string"}]}""");
        await SaveDraftAsync(app.Id, DefinitionKind.RolePermissions, "reader",
            """{"permissions":[{"action":"read","entity":"Order","field":"amount"},{"action":"read","entity":"Order","field":"label"}]}""");
        const string viewContent = """{"entity":"Order","role":"reader","fields":["amount","label"]}""";
        await SaveDraftAsync(app.Id, DefinitionKind.ReportingView, "orders_reader", viewContent);
        var parameters = withParameters
            ? """[{"name":"from","type":"date","required":true}]"""
            : "[]";
        var reportContent = $$"""{"title":"Orders by Partner","view":"orders_reader","parameters":{{parameters}},"layout":{{System.Text.Json.JsonSerializer.Serialize(DefaultLayout)}}}""";
        await SaveDraftAsync(app.Id, DefinitionKind.Report, reportKey, reportContent);
        var changed = await Applications.GetChangedDraftsAsync(app.Id);
        var releaseNo = (await Applications.PublishAsync(app.Id, AdminId, "Admin", changed, []))!.Value;
        var created = await Views.CreateAsync(app.Id, AdminId, releaseNo, "orders_reader", viewContent);
        await ExecuteAsync(
            "INSERT INTO records.business_records (id, application_id, entity, data, data_model_version) VALUES (gen_random_uuid(), $1, 'Order', $2::jsonb, 1)",
            app.Id, """{"amount": 125.5, "label": "Order A"}""");
        return (app.Id, slug, created.ViewName!);
    }

    public Task DisposeAsync() => provider.DisposeAsync().AsTask();

    private static async Task<bool> ExecuteDdlAsync(ReportingViewDdlRequest request, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var qualified = $"reports.{ManagedTables.QuoteIdentifier(request.ViewName)}";
        var statements = request.Sql.StartsWith("DROP", StringComparison.Ordinal)
            ? new[] { request.Sql }
            : new[]
            {
                request.Sql,
                $"REVOKE ALL ON {qualified} FROM PUBLIC",
                $"GRANT SELECT ON {qualified} TO egx_reporting",
                "GRANT USAGE ON SCHEMA reports TO egx_reporting",
            };
        foreach (var statement in statements)
        {
            await using var cmd = new NpgsqlCommand(statement, conn, tx);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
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
