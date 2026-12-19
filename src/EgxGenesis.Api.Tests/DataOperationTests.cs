using System.Net;
using System.Net.Sockets;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>#93: shared Data Operation validation rules for Publish and runtime.</summary>
public sealed class DataOperationTests
{
    private static DataOperation Valid(DataOperationKind kind = DataOperationKind.Sql) => new(
        "orders-read", kind, "select id, status from orders where status = :status limit 20",
        [new("status", "string")], [new DataOperationOutput("id", "string", "id")],
        ReadOnly: true, Idempotent: true, TimeoutSeconds: 30, MaxRows: 100);

    [Theory]
    [InlineData("select id from orders where name = :name || 'x'")]
    [InlineData("select id from orders where name = :name || :suffix")]
    [InlineData("select E'\\'' || :suffix")]
    public void Concatenated_sql_is_rejected(string sql)
    {
        var operation = new DataOperation(
            "orders-read", DataOperationKind.Sql, sql,
            [new("name", "string")], [], ReadOnly: true, Idempotent: true,
            TimeoutSeconds: 30, MaxRows: 100);

        var error = Assert.Single(DataOperationValidator.Validate(
            operation, sourceMode: "test", sourceWritable: false));

        Assert.Equal("concatenated_sql", error.Code);
        Assert.Equal("sql", error.Field);

        // Runtime calls the same validator before it resolves a secret or opens a connection.
        var connector = new SqlConnector(new FakeEgressGuard(null), new FakeDataSources(null),
            new InMemorySecretStore());
        var result = connector.ExecuteAsync(Guid.NewGuid(), operation, new Dictionary<string, object?>(),
            CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("concatenated_sql", result.ErrorCode);
    }

    public static IEnumerable<object[]> PublishRules()
    {
        yield return [Valid(), false, Array.Empty<string>()];
        yield return [Valid(DataOperationKind.OracleSql), false, Array.Empty<string>()];
        yield return [Valid() with { Sql = " " }, false, new[] { "sql_required" }];
        yield return [Valid() with { Sql = "select id from orders where name = :name || 'x'", Inputs = [new("name", "string")] },
            false, new[] { "concatenated_sql" }];
        yield return [Valid() with { Sql = "select id from orders where status = :status", Inputs = [] },
            false, new[] { "unbound_parameter" }];
        yield return [Valid() with { Sql = "select 1", Inputs = [new("status", "string")] },
            false, new[] { "unknown_input" }];
        yield return [Valid() with { Sql = "select 1; delete from orders" },
            false, new[] { "multiple_statements" }];
        // An escape string's \' pair ends the string, so the ; after E'\'' is top level.
        yield return [Valid() with { Sql = "select E'\\'' ; select 1" },
            false, new[] { "multiple_statements" }];
        yield return [Valid() with { Outputs = [new DataOperationOutput("id", "string", "")] },
            false, new[] { "output_column_missing" }];
        yield return [Valid() with { TimeoutSeconds = 61 }, false, new[] { "timeout_too_large" }];
        yield return [Valid() with { MaxRows = 5001 }, false, new[] { "rows_too_large" }];
        yield return [Valid(), true, new[] { "read_only_mismatch" }];
        yield return [Valid() with { ReadOnly = false }, false, new[] { "write_on_select_only" }];
    }

    [Theory]
    [MemberData(nameof(PublishRules))]
    public void Publish_rules(DataOperation operation, bool sourceWritable, string[] expected)
    {
        var errors = DataOperationValidator.Validate(operation, "test", sourceWritable);

        Assert.Equal(expected, errors.Select(error => error.Code).ToArray());
    }

    [Fact]
    public async Task Read_only_mismatch()
    {
        var operation = Valid() with { DataSource = "orders-write" };

        var direct = Assert.Single(DataOperationValidator.Validate(
            operation, sourceMode: "test", sourceWritable: true));
        Assert.Equal("read_only_mismatch", direct.Code);

        var source = new DataSource(Guid.NewGuid(), Guid.NewGuid(), "orders-write", "Orders", "postgres",
            "read_write", false, "bao://secret/data/applications/x/orders-write",
            ["db.internal:5432"], "{}");
        var services = new ServiceCollection();
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused",
            _ => new InMemorySecretStore());
        services.AddSingleton<IDataSources>(new FakeDataSources(source));
        await using var provider = services.BuildServiceProvider();
        var seam = provider.GetRequiredService<IDataOperationValidator>();

        var content =
            """
            {"dataSource":"orders-write","kind":"sql","sql":"select id from orders where status = :status",
             "inputs":[{"name":"status","type":"string"}],"outputs":[],
             "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}
            """;
        var drafts = new[] { new DraftDefinition(DefinitionKind.DataOperation, "orders-read", content, 1) };
        var errors = await DefinitionValidator.ValidateAsync(Guid.NewGuid(), drafts, null!,
            new FakeApplications(""), dataOperations: seam);

        var publishError = Assert.Throws<DefinitionValidationException>(
            () => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.DataOperation, publishError.Kind);
        Assert.Equal("orders-read", publishError.Key);
        Assert.Contains(publishError.Errors, message => message.Contains("read_only_mismatch",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pinned_release_runs_its_own_definition()
    {
        var applications = new FakeApplications(
            Definition("select 2 as active"), releaseFive: (Definition("select 3 as pinned"), Version: 2));
        var source = new DataSource(Guid.NewGuid(), Guid.NewGuid(), "orders-read", "Orders", "postgres",
            "read_only", false, "bao://secret/data/applications/x/orders-read",
            ["db.internal:5432"], "{}");
        var connector = new RecordingConnector();
        var services = new ServiceCollection();
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused",
            _ => new InMemorySecretStore());
        services.AddSingleton<IDataSources>(new FakeDataSources(source));
        services.AddSingleton<IApplications>(applications);
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Sql, (_, _) => connector);
        await using var provider = services.BuildServiceProvider();
        var integrations = provider.GetRequiredService<IIntegrations>();

        // A running instance pins Release 5, which pins Data Operation Version 2: it runs
        // that Version's SQL even though a newer active Release changed it, and gets the
        // pinned Version's declared outputs back. The release number must reach
        // GetReleaseDefinitionAsync, not the Definition-Version lookup.
        var pinned = await integrations.RunAsync(Guid.NewGuid(), "orders-read",
            new Dictionary<string, object?>(), Guid.NewGuid(), [], CancellationToken.None, releaseNo: 5);

        Assert.Equal(OperationOutcome.Ok, pinned.Outcome);
        Assert.Equal(5, applications.ReleaseRequested);
        Assert.False(applications.ActiveRequested);
        Assert.Equal("select 3 as pinned", connector.Operation!.Sql);
        Assert.NotNull(pinned.DeclaredOutputs);
        Assert.Equal("v", Assert.Single(pinned.DeclaredOutputs!).Name);

        // Without a pin (Test route, Lookups #158), the active definition runs.
        var active = await integrations.RunAsync(Guid.NewGuid(), "orders-read",
            new Dictionary<string, object?>(), Guid.NewGuid(), [], CancellationToken.None);

        Assert.Equal(OperationOutcome.Ok, active.Outcome);
        Assert.True(applications.ActiveRequested);
        Assert.Equal("select 2 as active", connector.Operation!.Sql);
    }

    private static string Definition(string sql) =>
        $$"""
        {"dataSource":"orders-read","kind":"sql","sql":"{{sql}}","inputs":[],
         "outputs":[{"name":"v","type":"string","column":"v"}],
         "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}
        """;
}

/// <summary>#93: the Oracle and PostgreSQL kinds both parse and the PostgreSQL connector binds
/// named parameters, reads a single statement and enforces timeout and row cap.</summary>
[Collection("Postgres")]
public sealed class DataOperationSqlConnectorTests
{
    private static readonly Guid App = Guid.NewGuid();

    [Fact]
    public async Task Timeout_and_row_cap()
    {
        var secrets = new InMemorySecretStore();
        var reference = await secrets.WriteAsync(App, "db", "egx-integrations-dev-only");
        var source = new DataSource(Guid.NewGuid(), App, "orders-read", "Orders", "postgres", "read_only",
            false, reference, ["db.internal:5432"],
            """{"host":"db.internal","port":5432,"database":"egx_genesis","username":"egx_integrations"}""");
        var egress = new FakeEgressGuard(IPAddress.Loopback);
        var connector = new SqlConnector(egress, new FakeDataSources(source), secrets);

        var timeoutOperation = new DataOperation("orders-read", DataOperationKind.Sql,
            "select pg_sleep(2)", [], [], ReadOnly: true, Idempotent: true, TimeoutSeconds: 1, MaxRows: 100);
        var timedOut = await connector.ExecuteAsync(App, timeoutOperation,
            new Dictionary<string, object?>(), CancellationToken.None);
        Assert.Equal(OperationOutcome.Timeout, timedOut.Outcome);
        Assert.Contains(egress.CheckedUris, uri => uri.Scheme == "tcp" && uri.Host == "db.internal" && uri.Port == 5432);

        var cappedOperation = new DataOperation("orders-read", DataOperationKind.Sql,
            "select generate_series(1, 100) as n", [], [new DataOperationOutput("n", "integer", "n")],
            ReadOnly: true, Idempotent: true, TimeoutSeconds: 30, MaxRows: 5);
        var capped = await connector.ExecuteAsync(App, cappedOperation,
            new Dictionary<string, object?>(), CancellationToken.None);

        Assert.Equal(OperationOutcome.Ok, capped.Outcome);
        Assert.Equal(6, capped.Rows.Count); // up to maxRows + 1, so the caller can detect truncation
        Assert.Equal(1L, Convert.ToInt64(capped.Rows[0]["n"]));
    }

    [Fact]
    public async Task Parameter_binding_and_single_statement()
    {
        Assert.Empty(DataOperationValidator.ValidateSql(
            "select id from orders where id = :id and name = :name::text",
            [new("id", "integer"), new("name", "string")]));
        Assert.Empty(DataOperationValidator.ValidateSql(
            "select ':not_a_param' as quoted -- :comment || ;\n /* :also || ; */",
            []));
        var multiple = Assert.Single(DataOperationValidator.ValidateSql("select 1; select 2", []));
        Assert.Equal("multiple_statements", multiple.Code);
        Assert.Equal("sql", multiple.Field);
        Assert.Equal("concatenated_sql", Assert.Single(DataOperationValidator.ValidateSql(
            "select 'ok' || :name", [new("name", "string")])).Code);
        Assert.Equal("unknown_input", Assert.Single(DataOperationValidator.ValidateSql(
            "select 1", [new("unused", "string")])).Code);
        Assert.Equal("unbound_parameter", Assert.Single(DataOperationValidator.ValidateSql(
            "select :missing", [])).Code);

        var secrets = new InMemorySecretStore();
        var reference = await secrets.WriteAsync(App, "db", "egx-integrations-dev-only");
        var source = new DataSource(Guid.NewGuid(), App, "orders-read", "Orders", "postgres", "read_only",
            false, reference, ["db.internal:5432"],
            """{"host":"db.internal","port":5432,"database":"egx_genesis","username":"egx_integrations"}""");
        var connector = new SqlConnector(new FakeEgressGuard(IPAddress.Loopback),
            new FakeDataSources(source), secrets);
        var operation = new DataOperation("orders-read", DataOperationKind.Sql,
            """
            select :status as status, cast(:count as integer) as count,
                   'a || b; c' as literal, ':ignored' as quoted -- :comment || ;
            """,
            [new("status", "string"), new("count", "integer")],
            [
                new DataOperationOutput("status", "string", "status"),
                new DataOperationOutput("count", "integer", "count"),
                new DataOperationOutput("literal", "string", "literal"),
                new DataOperationOutput("quoted", "string", "quoted"),
            ],
            ReadOnly: true, Idempotent: true, TimeoutSeconds: 30, MaxRows: 10);

        var result = await connector.ExecuteAsync(App, operation,
            new Dictionary<string, object?> { ["status"] = "open", ["count"] = 2L },
            CancellationToken.None);

        Assert.True(result.Outcome == OperationOutcome.Ok, $"{result.Outcome}: {result.ErrorCode} {result.Message}");
        var row = Assert.Single(result.Rows);
        Assert.Equal("open", row["status"]);
        Assert.Equal(2L, Convert.ToInt64(row["count"]));
        Assert.Equal("a || b; c", row["literal"]);
        Assert.Equal(":ignored", row["quoted"]);
    }
}

internal sealed class FakeDataSources(DataSource? source) : IDataSources
{
    public Task<DataSource> CreateAsync(Guid applicationId, Guid actorId, CreateDataSourceRequest request,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<DataSource?> FindAsync(Guid applicationId, string key,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(source is not null && source.Key == key ? source : null);

    public Task<IReadOnlyList<DataSource>> ListAsync(Guid applicationId,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<DataSource?> UpdateAsync(Guid applicationId, Guid actorId, string key,
        UpdateDataSourceRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

internal sealed class FakeEgressGuard(IPAddress? address, string? reason = null) : IEgressGuard
{
    public List<Uri> CheckedUris { get; } = [];

    public Task<EgressCheck> CheckAsync(DataSource dataSource, Uri uri, CancellationToken cancellationToken)
    {
        CheckedUris.Add(uri);
        return Task.FromResult(address is null
            ? EgressCheck.Refused(reason ?? "egx.test.refused")
            : EgressCheck.Permit(address));
    }

    public Task<HttpResponseMessage> SendAsync(DataSource dataSource, HttpRequestMessage request,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<Stream> ConnectAsync(DataSource dataSource, string host, int port,
        CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>#93 review: proves RunAsync resolves the pinned Release's Definition through
/// <see cref="IApplications.GetReleaseDefinitionAsync"/> — a Release number, not the
/// per-Definition Version counter (<see cref="IApplications.GetDefinitionVersionAsync"/>
/// is refused so a wrong call fails the test). Every other member is refused too.</summary>
internal sealed class FakeApplications(string activeContent, (string Content, int Version)? releaseFive = null)
    : IApplications
{
    public int? ReleaseRequested { get; private set; }
    public bool ActiveRequested { get; private set; }

    Task<ActiveDefinition?> IApplications.GetReleaseDefinitionAsync(Guid applicationId, int releaseNo,
        DefinitionKind kind, string key, CancellationToken cancellationToken)
    {
        ReleaseRequested = releaseNo;
        ActiveDefinition? definition =
            releaseFive is { } pinned && releaseNo == 5
                ? new ActiveDefinition(kind, key, pinned.Version, pinned.Content)
                : null;
        return Task.FromResult(definition);
    }

    Task<ActiveDefinition?> IApplications.GetActiveDefinitionAsync(Guid applicationId, DefinitionKind kind,
        string key, CancellationToken cancellationToken)
    {
        ActiveRequested = true;
        return Task.FromResult<ActiveDefinition?>(new ActiveDefinition(kind, key, 5, activeContent));
    }

    Task<ActiveDefinition?> IApplications.GetDefinitionVersionAsync(Guid applicationId, DefinitionKind kind,
        string key, int version, CancellationToken cancellationToken) => throw new NotSupportedException();

    Task<Draft> IApplications.SaveDraftAsync(Guid applicationId, Guid actorId, DefinitionKind kind, string key,
        string content, int expectedRevision, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<Draft?> IApplications.GetDraftAsync(Guid applicationId, DefinitionKey key,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<DraftDefinition>> IApplications.GetChangedDraftsAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<DraftDefinition>> IApplications.GetDraftsAsync(Guid applicationId, DefinitionKind kind,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DraftDefinition>>([]);
    Task<int> IApplications.GetNextDataModelVersionAsync(Guid applicationId, string entity,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<string>> IApplications.GetRoleKeysAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<int?> IApplications.PublishAsync(Guid applicationId, Guid actorId, string actorName,
        IReadOnlyList<DraftDefinition> drafts, IReadOnlyList<WorkflowReleasePin> workflows,
        IReadOnlyList<PluginPin>? plugins, CancellationToken cancellationToken,
        Func<int, IReadOnlyList<EndpointDefinition>, string>? openApiBuilder) =>
        throw new NotSupportedException();
    Task<IReadOnlyList<EnabledPlugin>> IApplications.GetEnabledPluginsAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IApplications.SetPluginEnabledAsync(Guid applicationId, Guid actorId, string pluginId, bool enabled,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<WorkflowReleasePin>> IApplications.GetActiveReleaseWorkflowsAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<WorkflowReleasePin>> IApplications.GetReleaseWorkflowsAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<ActiveDefinition>> IApplications.GetActiveDefinitionsAsync(Guid applicationId,
        DefinitionKind? kind, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<ActiveDefinition>> IApplications.GetReleaseDefinitionsAsync(Guid applicationId,
        int releaseNo, DefinitionKind? kind, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<string?> IApplications.GetReleaseOpenApiAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ReviewState> IApplications.GetReviewAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IApplications.ReturnAsync(Guid applicationId, Guid reviewerId, DefinitionKind kind, string key, string note,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task IApplications.SubmitAsync(Guid applicationId, Guid creatorId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<bool> IApplications.RollbackAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ApplicationTransaction> IApplications.BeginAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<RollbackResult> IApplications.RollbackAsync(Guid applicationId, int releaseNo,
        ApplicationTransaction transaction, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<ReleaseInfo>> IApplications.ListReleasesAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<int?> IApplications.GetActiveReleaseNoAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ActiveRelease?> IApplications.GetActiveReleaseAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyDictionary<Guid, ActiveRelease>> IApplications.GetActiveReleasesAsync(
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ApplicationInfo?> IApplications.GetAsync(Guid applicationId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ApplicationInfo?> IApplications.FindBySlugAsync(string slug,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<ApplicationInfo>> IApplications.ListAsync(
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ApplicationInfo?> IApplications.CreateAsync(string slug, string name,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<ApplicationInfo?> IApplications.RenameAsync(Guid applicationId, string slug,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<bool> IApplications.SetExternalAsync(Guid applicationId, bool external,
        ApplicationTransaction transaction, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<string?> IApplications.GetReleasePackageHashAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<int> IApplications.ImportReleaseAsync(Guid applicationId, Guid actorId, int releaseNo, string manifest,
        IReadOnlyList<PackageDefinition> definitions, IReadOnlyDictionary<string, string> dataSources,
        IReadOnlyList<WorkflowReleasePin> workflows, string packageHash,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<int> IApplications.PublishImportedAsync(Guid applicationId, Guid actorId, int releaseNo,
        CancellationToken cancellationToken) => throw new NotSupportedException();
}
