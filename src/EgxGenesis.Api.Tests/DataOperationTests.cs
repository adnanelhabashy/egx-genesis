using System.Net;
using System.Net.Sockets;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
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
        var errors = await DefinitionValidator.ValidateAsync(Guid.NewGuid(), drafts, null!, null!,
            dataOperations: seam);

        var publishError = Assert.Throws<DefinitionValidationException>(
            () => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.DataOperation, publishError.Kind);
        Assert.Equal("orders-read", publishError.Key);
        Assert.Contains(publishError.Errors, message => message.Contains("read_only_mismatch",
            StringComparison.Ordinal));
    }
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
