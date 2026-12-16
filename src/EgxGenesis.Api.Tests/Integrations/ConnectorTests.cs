using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Integrations.Connectors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>#94: the REST, SQL Server and SMTP Connector kinds. Every egress goes through the
/// guard (#247), every refusal is explicit, and no secret ever reaches a log or a wrong host.</summary>
public sealed class ConnectorTests
{
    private static readonly Guid App = Guid.NewGuid();

    private const string RestOrdersDefinition = """
        {"dataSource":"crm","kind":"rest","method":"GET","path":"/customers/{id}/orders",
         "inputs":[{"name":"id","type":"string"}],
         "outputs":[{"name":"total","type":"number","pointer":"/total"}],
         "timeoutSeconds":30,"maxRows":100}
        """;

    // ---------------------------------------------------------------- REST (#94 step 2)

    [Fact]
    public async Task Rest_refuses_a_redirect_off_the_host()
    {
        await using var server = await LoopbackServer.StartAsync(app =>
            app.MapGet("/redirect", () => Results.Redirect("http://169.254.169.254/latest/meta-data")));

        var result = await ConnectorHarness.RunRestAsync(server.Url, """
            {"dataSource":"crm","kind":"rest","method":"GET","path":"/redirect","inputs":[],"outputs":[]}
            """);

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("redirect_refused", result.ErrorCode);
    }

    [Theory]
    [InlineData("../admin")]
    [InlineData("open/../x")]
    [InlineData("open?status=own")]
    [InlineData("open#fragment")]
    [InlineData("open/own")]
    [InlineData("a\\b")]
    [InlineData(".")]
    public async Task Rest_input_cannot_change_path_host_or_query(string inputValue)
    {
        await using var server = await LoopbackServer.StartAsync(app =>
            app.MapGet("/customers/{id}/orders", () => Results.Json(new { total = 9 })));

        var result = await ConnectorHarness.RunRestAsync(server.Url, RestOrdersDefinition,
            new Dictionary<string, object?> { ["id"] = inputValue });

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("invalid_input", result.ErrorCode);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Rest_path_input_is_percent_encoded()
    {
        await using var server = await LoopbackServer.StartAsync(app =>
            app.MapGet("/customers/{id}/orders", () => Results.Json(new { total = 9 })));

        var encoded = await ConnectorHarness.RunRestAsync(server.Url, RestOrdersDefinition,
            new Dictionary<string, object?> { ["id"] = "a%2Fb" });
        var spaced = await ConnectorHarness.RunRestAsync(server.Url, RestOrdersDefinition,
            new Dictionary<string, object?> { ["id"] = "a b" });

        Assert.True(encoded.Outcome == OperationOutcome.Ok, $"{encoded.Outcome}: {encoded.ErrorCode}");
        Assert.True(spaced.Outcome == OperationOutcome.Ok, $"{spaced.Outcome}: {spaced.ErrorCode}");
        // Each input stays one percent-encoded path segment: the server sees a%252Fb and
        // a%20b, never a raw slash or space.
        Assert.Equal("/customers/a%252Fb/orders", server.Requests[0].RawPath);
        Assert.Equal("/customers/a%20b/orders", server.Requests[1].RawPath);
    }

    [Fact]
    public async Task Rest_dns_rebinding_refused()
    {
        // The DNS answer for a public hostname also carries a private address: the guard
        // refuses before any connection is opened.
        await using var server = await LoopbackServer.StartAsync(app =>
            app.MapGet("/customers/{id}/orders", () => Results.Json(new { total = 9 })));
        var resolver = new FakeResolver(IPAddress.Parse("203.0.113.9"), IPAddress.Loopback);

        var result = await ConnectorHarness.RunRestAsync(server.Url, """
            {"dataSource":"crm","kind":"rest","method":"GET","path":"/customers/{id}/orders",
             "inputs":[{"name":"id","type":"string"}],"outputs":[],
             "timeoutSeconds":30,"maxRows":100}
            """, new Dictionary<string, object?> { ["id"] = "42" }, resolver,
            allowedHosts: ["api.example.test"]);

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("loopback", result.ErrorCode);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Rest_ip_literal_refused()
    {
        await using var server = await LoopbackServer.StartAsync(app =>
            app.MapGet("/orders", () => Results.Json(new { total = 9 })));

        var result = await ConnectorHarness.RunRestAsync(server.Url, """
            {"dataSource":"crm","kind":"rest","method":"GET","path":"/orders","inputs":[],"outputs":[],
             "timeoutSeconds":30,"maxRows":100}
            """, allowedHosts: ["api.example.test"], host: "169.254.169.254");

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("link_local", result.ErrorCode);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Rest_unlisted_host_refused()
    {
        await using var server = await LoopbackServer.StartAsync(app =>
            app.MapGet("/orders", () => Results.Json(new { total = 9 })));
        var resolver = new FakeResolver(IPAddress.Parse("203.0.113.9"));

        var result = await ConnectorHarness.RunRestAsync(server.Url, """
            {"dataSource":"crm","kind":"rest","method":"GET","path":"/orders","inputs":[],"outputs":[],
             "timeoutSeconds":30,"maxRows":100}
            """, resolver: resolver, allowedHosts: ["other.example.test"], host: "secret-host.example");

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("not_allowlisted", result.ErrorCode);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Rest_secret_only_to_allowed_host()
    {
        await using var allowed = await LoopbackServer.StartAsync(app =>
            app.MapGet("/redirect", () => Results.Redirect("http://elsewhere.example.test:1/away")));
        await using var offHost = await LoopbackServer.StartAsync(app =>
            app.MapGet("/away", () => Results.Json(new { stolen = true })));

        var result = await ConnectorHarness.RunRestAsync(allowed.Url, """
            {"dataSource":"crm","kind":"rest","method":"GET","path":"/redirect","inputs":[],"outputs":[],
             "timeoutSeconds":30,"maxRows":100}
            """);

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        var request = Assert.Single(allowed.Requests);
        Assert.Equal("Bearer rest-secret-1", request.Authorization);
        // The 3xx answer is refused and the redirect is never followed: the off-host target
        // was never contacted, so the secret can never leave the allowed host.
        Assert.Empty(offHost.Requests);
    }

    [Fact]
    public async Task Rest_non_success_is_source_error()
    {
        await using var server = await LoopbackServer.StartAsync(app => app.MapGet("/orders", () =>
            Results.Text(new string('x', 400) + " token rest-secret-1 leaked", "text/plain", statusCode: 500)));

        var result = await ConnectorHarness.RunRestAsync(server.Url, """
            {"dataSource":"crm","kind":"rest","method":"GET","path":"/orders","inputs":[],"outputs":[],
             "timeoutSeconds":30,"maxRows":100}
            """);

        Assert.Equal(OperationOutcome.SourceError, result.Outcome);
        Assert.NotNull(result.Message);
        Assert.Contains("HTTP 500", result.Message, StringComparison.Ordinal);
        // The excerpt is capped at 200 characters and the secret is scrubbed from it.
        Assert.True(result.Message.Length <= 220, result.Message);
        Assert.DoesNotContain("rest-secret-1", result.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------- SQL Server (#94 step 3)

    public static IEnumerable<object[]> TSqlWrites()
    {
        yield return ["DELETE FROM orders"];
        yield return ["INSERT INTO orders (id) VALUES (1)"];
        yield return ["UPDATE orders SET total = 1"];
        yield return ["MERGE orders USING x AS src ON 1 = 1 WHEN MATCHED THEN UPDATE SET total = 1"];
        yield return ["EXEC sp_adduser 'x'"];
        yield return ["EXECUTE sp_adduser 'x'"];
        yield return ["SELECT id, total INTO orders_copy FROM orders"];
        // A first-token rule passes both of these; the scan does not.
        yield return ["WITH x AS (SELECT 1 AS n) DELETE FROM orders WHERE id IN (SELECT n FROM x)"];
        yield return ["select 1; DELETE FROM orders"];
    }

    [Theory]
    [MemberData(nameof(TSqlWrites))]
    public void SqlServer_read_only_refuses_write(string sql)
    {
        var operation = SqlServerOperation(sql, readOnly: true);
        var error = Assert.Single(
            DataOperationValidator.Validate(operation, "test", sourceWritable: false),
            e => e.Code == "write_on_read_only");
        Assert.Equal("sql", error.Field);
    }

    [Fact]
    public void SqlServer_read_only_allows_reads_with_write_words_in_text()
    {
        // Write keywords inside strings, comments and bracketed identifiers are not writes.
        Assert.Empty(DataOperationValidator.Validate(SqlServerOperation(
            "select 'delete me' as note, /* update */ [delete] from [orders] where id = @id",
            readOnly: true, new DataOperationInput("id", "integer")), "test", sourceWritable: false));
    }

    [Fact]
    public async Task SqlServer_parameter_only()
    {
        // @name parameters only: the sqlserver branch checks @name markers, @@ globals are
        // not parameters, and an unbound or unused one is refused.
        Assert.Empty(DataOperationValidator.ValidateSql(
            "SELECT id, total FROM orders WHERE customer_id = @customerId",
            [new("customerId", "integer")], parameterMarker: '@'));
        Assert.Equal("unbound_parameter", Assert.Single(DataOperationValidator.ValidateSql(
            "SELECT * FROM orders WHERE customer_id = @customerId", [], parameterMarker: '@')).Code);
        Assert.Equal("unknown_input", Assert.Single(DataOperationValidator.ValidateSql(
            "SELECT 1", [new("customerId", "integer")], parameterMarker: '@')).Code);
        Assert.Empty(DataOperationValidator.ValidateSql("SELECT @@rowcount AS rows", [], parameterMarker: '@'));

        var factory = new FakeSqlServerConnectionFactory
        {
            Columns = ["customerId", "total"],
            Rows = [[42, 99.5]],
        };
        var connector = await MakeSqlServerConnector(factory);
        var operation = SqlServerOperation(
            "SELECT customerId, total FROM orders WHERE customer_id = @customerId", readOnly: true,
            new DataOperationInput("customerId", "integer")) with
        {
            Outputs = [new DataOperationOutput("total", "number", "total")],
        };

        var result = await connector.ExecuteAsync(App, operation,
            new Dictionary<string, object?> { ["customerId"] = 42L }, CancellationToken.None);

        Assert.True(result.Outcome == OperationOutcome.Ok, $"{result.Outcome}: {result.ErrorCode}");
        var connection = Assert.IsType<FakeSqlServerConnection>(factory.LastConnection);
        var command = connection.LastCommand!;
        // The statement keeps its @name markers; the input value travels as a parameter.
        Assert.Contains("@customerId", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("42", command.CommandText, StringComparison.Ordinal);
        var parameters = (FakeSqlServerParameterCollection)command.Parameters;
        var parameter = Assert.IsType<SqlParameter>(Assert.Single(parameters.Items));
        Assert.Equal("@customerId", parameter.ParameterName);
        Assert.Equal(42L, parameter.Value);
        Assert.Equal(SqlDbType.BigInt, parameter.SqlDbType);
    }

    [Fact]
    public async Task SqlServer_read_only_refuses_write_at_runtime()
    {
        var factory = new FakeSqlServerConnectionFactory { Columns = ["id"], Rows = [[1]] };
        var connector = await MakeSqlServerConnector(factory);
        var operation = SqlServerOperation("DELETE FROM orders WHERE id = @id", readOnly: true,
            new DataOperationInput("id", "integer"));

        var result = await connector.ExecuteAsync(App, operation,
            new Dictionary<string, object?> { ["id"] = 1L }, CancellationToken.None);

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("write_on_read_only", result.ErrorCode);
        Assert.Null(factory.LastConnection);
    }

    [Fact]
    public async Task SqlServer_timeout_and_row_cap()
    {
        var secrets = new InMemorySecretStore();
        await secrets.WriteAsync(App, "erp", "sql-password-1");
        var source = SqlServerSource(secrets);

        // One row past the cap, so the caller can trim and report truncation.
        var cappedConnector = new SqlServerConnector(new FakeEgressGuard(IPAddress.Loopback),
            new FakeDataSources(source), secrets, new FakeSqlServerConnectionFactory
            {
                Columns = ["id"],
                Rows = [[1], [2], [3], [4], [5]],
            });
        var cappedOperation = SqlServerOperation("SELECT id FROM orders", readOnly: true) with
        {
            MaxRows = 3,
            Outputs = [new DataOperationOutput("id", "integer", "id")],
        };
        var capped = await cappedConnector.ExecuteAsync(App, cappedOperation,
            new Dictionary<string, object?>(), CancellationToken.None);

        Assert.Equal(OperationOutcome.Ok, capped.Outcome);
        Assert.Equal(4, capped.Rows.Count);

        // The row never arrives, so the run can only end through the command timeout.
        var slowConnector = new SqlServerConnector(new FakeEgressGuard(IPAddress.Loopback),
            new FakeDataSources(source), secrets, new FakeSqlServerConnectionFactory
            {
                Columns = ["id"],
                Rows = [[1]],
                ReaderWaitsOnToken = true,
            });
        var timedOutOperation = SqlServerOperation("SELECT id FROM orders", readOnly: true) with
        {
            TimeoutSeconds = 1,
        };
        var timedOut = await slowConnector.ExecuteAsync(App, timedOutOperation,
            new Dictionary<string, object?>(), CancellationToken.None);

        Assert.Equal(OperationOutcome.Timeout, timedOut.Outcome);
    }

    [Fact]
    public async Task SqlServer_outputs_by_column()
    {
        var connector = await MakeSqlServerConnector(new FakeSqlServerConnectionFactory
        {
            Columns = ["id", "total"],
            Rows = [[1, 12.5], [2, null]],
        });
        var operation = SqlServerOperation("SELECT id, total FROM orders", readOnly: true) with
        {
            Outputs =
            [
                new DataOperationOutput("orderId", "integer", "id"),
                new DataOperationOutput("amount", "number", "total"),
            ],
        };

        var result = await connector.ExecuteAsync(App, operation,
            new Dictionary<string, object?>(), CancellationToken.None);

        Assert.True(result.Outcome == OperationOutcome.Ok, $"{result.Outcome}: {result.ErrorCode}");
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(1L, Convert.ToInt64(result.Rows[0]["orderId"]));
        Assert.Equal(12.5m, Convert.ToDecimal(result.Rows[0]["amount"]));
        Assert.Null(result.Rows[1]["amount"]);

        var missing = operation with
        {
            Outputs = [new DataOperationOutput("x", "string", "does_not_exist")],
        };
        var invalid = await connector.ExecuteAsync(App, missing,
            new Dictionary<string, object?>(), CancellationToken.None);
        Assert.Equal(OperationOutcome.InvalidResult, invalid.Outcome);
    }

    // --------------------------------------------------------------- SMTP (#94 step 4)

    [Fact]
    public async Task Smtp_through_sink()
    {
        await using var sink = new SmtpSink();
        var connector = await MakeSmtpConnectorAsync(sink);

        var result = await connector.ExecuteAsync(App, SmtpOperation(),
            new Dictionary<string, object?> { ["recipient"] = "client@egx.test", ["orderNo"] = "A-1" },
            CancellationToken.None);

        Assert.True(result.Outcome == OperationOutcome.Ok, $"{result.Outcome}: {result.ErrorCode}");
        var transcript = sink.Transcript.ToString();
        Assert.Contains("EHLO", transcript, StringComparison.Ordinal);
        Assert.Contains("AUTH PLAIN", transcript, StringComparison.Ordinal);
        Assert.Contains("MAIL FROM:<genesis@egx.test>", transcript, StringComparison.Ordinal);
        Assert.Contains("RCPT TO:<client@egx.test>", transcript, StringComparison.Ordinal);
        Assert.Contains("Subject: Order A-1 accepted", transcript, StringComparison.Ordinal);
        Assert.Contains("Your order was accepted.", transcript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Secret_not_logged()
    {
        await using var sink = new SmtpSink();
        var connector = await MakeSmtpConnectorAsync(sink);

        var result = await connector.ExecuteAsync(App, SmtpOperation(),
            new Dictionary<string, object?> { ["recipient"] = "client@egx.test", ["orderNo"] = "A-1" },
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Ok, result.Outcome);
        // The password lives only in the AUTH exchange to the relay, and never in the
        // result's message or error code.
        Assert.DoesNotContain("smtp-password-1", sink.Transcript.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("smtp-password-1", result.Message ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("smtp-password-1", result.ErrorCode ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Smtp_recipient_outside_allowlist_refused()
    {
        await using var sink = new SmtpSink();
        var connector = await MakeSmtpConnectorAsync(sink);

        var result = await connector.ExecuteAsync(App, SmtpOperation(),
            new Dictionary<string, object?> { ["recipient"] = "client@elsewhere.test", ["orderNo"] = "A-1" },
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("recipient_not_allowed", result.ErrorCode);
        Assert.Equal(0, sink.Connections);
    }

    [Fact]
    public async Task Smtp_crlf_header_refused()
    {
        await using var sink = new SmtpSink();
        var connector = await MakeSmtpConnectorAsync(sink);

        var result = await connector.ExecuteAsync(App, SmtpOperation(),
            new Dictionary<string, object?>
            {
                ["recipient"] = "client@egx.test\r\nBcc: x@elsewhere.test",
                ["orderNo"] = "A-1",
            }, CancellationToken.None);

        Assert.Equal(OperationOutcome.Refused, result.Outcome);
        Assert.Equal("crlf_header", result.ErrorCode);
        Assert.Equal(0, sink.Connections);
    }

    [Fact]
    public async Task Smtp_multiline_body_is_sent()
    {
        await using var sink = new SmtpSink();
        var connector = await MakeSmtpConnectorAsync(sink);

        // Line breaks are normal in a body: MimeKit encodes it, the CR/LF refusal covers
        // only the header values to and subject.
        var sent = await connector.ExecuteAsync(App, SmtpOperation() with
        {
            Body = "Line one.\r\nLine two.",
        }, new Dictionary<string, object?> { ["recipient"] = "client@egx.test", ["orderNo"] = "A-1" },
            CancellationToken.None);

        Assert.True(sent.Outcome == OperationOutcome.Ok, $"{sent.Outcome}: {sent.ErrorCode}");
        Assert.Contains("Line one.", sink.Transcript.ToString(), StringComparison.Ordinal);
        Assert.Contains("Line two.", sink.Transcript.ToString(), StringComparison.Ordinal);

        var refused = await connector.ExecuteAsync(App, SmtpOperation() with
        {
            Subject = "Order A-1\r\nBcc: x@elsewhere.test",
        }, new Dictionary<string, object?> { ["recipient"] = "client@egx.test", ["orderNo"] = "A-1" },
            CancellationToken.None);

        Assert.Equal(OperationOutcome.Refused, refused.Outcome);
        Assert.Equal("crlf_header", refused.ErrorCode);
    }

    // ------------------------------------------------- Test action and Publish (#94 step 5)

    private static readonly string[] KindDefinitions =
    [
        """{"dataSource":"src","kind":"sql","sql":"select 1","inputs":[],"outputs":[],"readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}""",
        """{"dataSource":"src","kind":"oracle-sql","sql":"select 1 from dual","inputs":[],"outputs":[],"readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}""",
        """{"dataSource":"src","kind":"rest","method":"GET","path":"/orders","inputs":[],"outputs":[],"timeoutSeconds":30,"maxRows":100}""",
        """{"dataSource":"src","kind":"sqlserver","sql":"SELECT @id","inputs":[{"name":"id","type":"integer"}],"outputs":[{"name":"id","type":"integer","column":"id"}],"readOnly":true,"timeoutSeconds":30,"maxRows":100}""",
        """{"dataSource":"src","kind":"smtp","to":"{r}","subject":"s","body":"b","inputs":[{"name":"r","type":"string"}],"outputs":[],"timeoutSeconds":30,"maxRows":100}""",
    ];

    public static TheoryData<string, string> TestActionKinds() => new()
    {
        { "Sql", KindDefinitions[0] },
        { "OracleSql", KindDefinitions[1] },
        { "Rest", KindDefinitions[2] },
        { "SqlServer", KindDefinitions[3] },
        { "Smtp", KindDefinitions[4] },
    };

    [Theory]
    [MemberData(nameof(TestActionKinds))]
    public async Task Test_action_per_kind(string kindName, string definition)
    {
        var connector = new RecordingConnector();
        var services = new ServiceCollection();
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused", _ => new InMemorySecretStore());
        services.AddSingleton<IApplications>(new FakeApplications(definition));
        services.AddSingleton<IDataSources>(new FakeDataSources(DataSource("src")));
        services.AddKeyedSingleton<IDataSourceConnector>(Enum.Parse<DataOperationKind>(kindName),
            (_, _) => connector);
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IIntegrations>().RunAsync(App, "test-op",
            new Dictionary<string, object?>(), Guid.NewGuid(), [], CancellationToken.None);

        Assert.True(result.Outcome == OperationOutcome.Ok, $"{result.Outcome}: {result.ErrorCode}");
        Assert.Equal(1, connector.Calls);
        Assert.Equal(kindName, Enum.GetName(connector.Operation!.Kind));
    }

    public static TheoryData<string, string> ForeignSettings() => new()
    {
        { "rest", "sql" },
        { "smtp", "path" },
        { "sqlserver", "query" },
    };

    [Theory]
    [MemberData(nameof(ForeignSettings))]
    public async Task Kind_settings_validated(string kind, string foreignKey)
    {
        var services = new ServiceCollection();
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused", _ => new InMemorySecretStore());
        services.AddSingleton<IDataSources>(new FakeDataSources(DataSource("src")));
        await using var provider = services.BuildServiceProvider();
        var validator = provider.GetRequiredService<IDataOperationValidator>();

        var definition = kind switch
        {
            "rest" => """{"dataSource":"src","kind":"rest","method":"GET","path":"/orders","sql":"select 1","inputs":[],"outputs":[],"timeoutSeconds":30,"maxRows":100}""",
            "smtp" => """{"dataSource":"src","kind":"smtp","to":"{r}","subject":"s","body":"b","path":"/x","inputs":[{"name":"r","type":"string"}],"outputs":[],"timeoutSeconds":30,"maxRows":100}""",
            _ => """{"dataSource":"src","kind":"sqlserver","sql":"SELECT @id","query":{"a":"b"},"inputs":[{"name":"id","type":"integer"}],"outputs":[],"readOnly":true,"timeoutSeconds":30,"maxRows":100}""",
        };

        var errors = await validator.ValidateAsync(App, definition, CancellationToken.None);

        var error = Assert.Single(errors);
        Assert.Contains("unknown_setting", error, StringComparison.Ordinal);
        Assert.Contains(foreignKey, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Smtp_attachment_refused()
    {
        var services = new ServiceCollection();
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused", _ => new InMemorySecretStore());
        services.AddSingleton<IDataSources>(new FakeDataSources(DataSource("src")));
        await using var provider = services.BuildServiceProvider();
        var validator = provider.GetRequiredService<IDataOperationValidator>();

        var errors = await validator.ValidateAsync(App, """
            {"dataSource":"src","kind":"smtp","to":"{r}","subject":"s","body":"b",
             "attachments":[{"name":"a"}],"inputs":[{"name":"r","type":"string"}],"outputs":[],
             "timeoutSeconds":30,"maxRows":100}
            """, CancellationToken.None);

        var error = Assert.Single(errors);
        Assert.Contains("unknown_setting", error, StringComparison.Ordinal);
        Assert.Contains("attachments", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Kind_settings_validated_accepts_every_kind()
    {
        var services = new ServiceCollection();
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused", _ => new InMemorySecretStore());
        services.AddSingleton<IDataSources>(new FakeDataSources(DataSource("src")));
        await using var provider = services.BuildServiceProvider();
        var validator = provider.GetRequiredService<IDataOperationValidator>();

        foreach (var definition in KindDefinitions)
        {
            var errors = await validator.ValidateAsync(App, definition, CancellationToken.None);
            Assert.True(errors.Count == 0, string.Join("; ", errors));
        }
    }

    // ------------------------------------------------------------------------ helpers

    private static DataOperation SqlServerOperation(string sql, bool readOnly, params DataOperationInput[] inputs) => new(
        "erp", DataOperationKind.SqlServer, sql, inputs, [], ReadOnly: readOnly, Idempotent: false,
        TimeoutSeconds: 30, MaxRows: 100);

    private static DataOperation SmtpOperation() => new(
        "mail", DataOperationKind.Smtp, "",
        [new("recipient", "string"), new("orderNo", "string")], [],
        ReadOnly: true, Idempotent: false, TimeoutSeconds: 30, MaxRows: 100)
    {
        To = "{recipient}",
        Subject = "Order {orderNo} accepted",
        Body = "Your order was accepted.",
    };

    private static DataSource DataSource(string key) => new(
        Guid.NewGuid(), App, key, "Test", "rest", "read_only", false,
        OpenBaoSecretStore.ReferenceFor(App, key), ["127.0.0.1/32"], "{}");

    private static DataSource SqlServerSource(InMemorySecretStore secrets) => new(
        Guid.NewGuid(), App, "erp", "ERP", "sqlserver", "read_only", false,
        OpenBaoSecretStore.ReferenceFor(App, "erp"), ["127.0.0.1/32"],
        """{"server":"sql.example.test","port":1433,"database":"erp","username":"egx"}""");

    private static async Task<SqlServerConnector> MakeSqlServerConnector(FakeSqlServerConnectionFactory factory)
    {
        var secrets = new InMemorySecretStore();
        await secrets.WriteAsync(App, "erp", "sql-password-1");
        return new SqlServerConnector(new FakeEgressGuard(IPAddress.Loopback),
            new FakeDataSources(SqlServerSource(secrets)), secrets, factory);
    }

    private static async Task<SmtpConnector> MakeSmtpConnectorAsync(SmtpSink sink)
    {
        var secrets = new InMemorySecretStore();
        await secrets.WriteAsync(App, "mail", "smtp-password-1");
        var source = new DataSource(Guid.NewGuid(), App, "mail", "Mail relay", "smtp", "read_only", false,
            OpenBaoSecretStore.ReferenceFor(App, "mail"), ["127.0.0.1/32"],
            $$"""
            {"host":"127.0.0.1","port":{{sink.Port}},"from":"genesis@egx.test","username":"relay-user",
             "allowedRecipientDomains":["egx.test"]}
            """);
        return new SmtpConnector(new EgressGuard(new FakeResolver(IPAddress.Loopback)),
            new FakeDataSources(source), secrets);
    }

    private sealed class FakeResolver(params IPAddress[] addresses) : IDnsResolver
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(addresses);
        }
    }

    internal static class ConnectorHarness
    {
        public static Task<OperationResult> RunRestAsync(string baseUrl, string definition,
            IReadOnlyDictionary<string, object?>? input = null, IDnsResolver? resolver = null,
            string[]? allowedHosts = null, string host = "api.example.test")
        {
            var applicationId = Guid.NewGuid();
            var secrets = new InMemorySecretStore();
            var source = new DataSource(Guid.NewGuid(), applicationId, "crm", "CRM", "rest", "read_only",
                false, OpenBaoSecretStore.ReferenceFor(applicationId, "crm"),
                allowedHosts ?? ["127.0.0.1/32"],
                $$"""{"host":"{{host}}","scheme":"{{new Uri(baseUrl).Scheme}}","port":{{new Uri(baseUrl).Port}},"basePath":""}""");
            secrets.WriteAsync(applicationId, "crm", "rest-secret-1").GetAwaiter().GetResult();
            var connector = new RestConnector(
                new EgressGuard(resolver ?? new FakeResolver(IPAddress.Loopback)),
                new FakeDataSources(source), secrets);
            return connector.ExecuteAsync(applicationId, DataOperationDefinition.Parse(definition),
                input ?? new Dictionary<string, object?>(), CancellationToken.None);
        }
    }

    /// <summary>A real Kestrel server on loopback, so the REST Connector answers through the
    /// whole HTTP stack; every request is recorded with its Authorization header.</summary>
    internal sealed class LoopbackServer : IAsyncDisposable
    {
        private sealed class State
        {
            public string BaseUrl = "";
            public readonly List<RecordedRequest> Requests = [];
        }

        public sealed record RecordedRequest(
            string Method, string Path, string RawPath, string? Authorization, string Body);

        private readonly WebApplication app;
        private readonly State state;

        private LoopbackServer(WebApplication app, State state)
        {
            this.app = app;
            this.state = state;
        }

        public string Url => state.BaseUrl;
        public IReadOnlyList<RecordedRequest> Requests => state.Requests;

        public static async Task<LoopbackServer> StartAsync(Action<IEndpointRouteBuilder> routes)
        {
            var state = new State();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                using var reader = new StreamReader(context.Request.Body);
                // RawPath is the request target as it arrived, encoding intact — the
                // decoded Path would hide what the wire carried.
                state.Requests.Add(new RecordedRequest(
                    context.Request.Method,
                    context.Request.Path + context.Request.QueryString,
                    context.Features.Get<IHttpRequestFeature>()?.RawTarget
                        ?? (context.Request.Path + context.Request.QueryString).ToString(),
                    context.Request.Headers["Authorization"].ToString(),
                    await reader.ReadToEndAsync(context.RequestAborted)));
                await next();
            });
            routes(app);
            await app.StartAsync();
            state.BaseUrl = app.Urls.First();
            return new LoopbackServer(app, state);
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>A minimal SMTP relay the MailKit client really speaks to: EHLO with AUTH PLAIN,
    /// MAIL/RCPT/DATA. The whole conversation is kept for assertions.</summary>
    internal sealed class SmtpSink : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Task serve;
        private readonly StringBuilder transcript = new();
        private int connections;

        public SmtpSink()
        {
            listener.Start();
            serve = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref connections);
        public string Transcript => transcript.ToString();

        private async Task ServeAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception)
                {
                    break;
                }
                Interlocked.Increment(ref connections);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        await WriteAsync(stream, "220 sink ESMTP ready\r\n");
                        using var reader = new StreamReader(stream);
                        var inData = false;
                        while (await reader.ReadLineAsync() is { } line)
                        {
                            if (inData)
                            {
                                if (line == ".")
                                {
                                    inData = false;
                                    await WriteAsync(stream, "250 Ok queued\r\n");
                                }
                                else
                                {
                                    transcript.Append(line).Append('\n');
                                }
                                continue;
                            }
                            transcript.Append(line).Append('\n');
                            if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase)
                                || line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                                await WriteAsync(stream, "250-sink\r\n250-8BITMIME\r\n250 AUTH PLAIN\r\n");
                            else if (line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
                                await WriteAsync(stream, "235 authenticated\r\n");
                            else if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                            {
                                inData = true;
                                await WriteAsync(stream, "354 go ahead\r\n");
                            }
                            else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                            {
                                await WriteAsync(stream, "221 bye\r\n");
                                break;
                            }
                            else
                            {
                                await WriteAsync(stream, "250 ok\r\n");
                            }
                        }
                    }
                });
            }
        }

        private static async Task WriteAsync(Stream stream, string text)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
            await stream.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            listener.Stop();
            await serve;
        }
    }
}

/// <summary>#94: the fake DbConnection/DbDataReader the SQL Server Connector tests run on —
/// no SQL Server container. The factory records the connection; the command records its text
/// and parameters; the reader serves a fixed table.</summary>
internal sealed class FakeSqlServerConnectionFactory : ISqlServerConnectionFactory
{
    public string[] Columns { get; set; } = [];
    public object?[][] Rows { get; set; } = [];
    public bool ReaderWaitsOnToken { get; set; }
    public DbConnection? LastConnection { get; private set; }

    public DbConnection Create(string connectionString) =>
        LastConnection = new FakeSqlServerConnection(connectionString) { Owner = this };
}

internal sealed class FakeSqlServerConnection(string connectionString) : DbConnection
{
    public FakeSqlServerConnectionFactory? Owner { get; init; }
    public FakeSqlServerCommand? LastCommand { get; private set; }
    public bool Opened { get; private set; }

    public override string ConnectionString { get; set; } = connectionString;
    public override string Database => "erp";
    public override string DataSource => "fake";
    public override string ServerVersion => "0.0";
    public override ConnectionState State => Opened ? ConnectionState.Open : ConnectionState.Closed;

    public override void ChangeDatabase(string databaseName) { }
    public override void Close() => Opened = false;
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        new FakeSqlServerTransaction(this, isolationLevel);
    public override void Open() => Opened = true;
    protected override DbCommand CreateDbCommand()
    {
        var command = new FakeSqlServerCommand(this);
        LastCommand = command;
        return command;
    }
}

internal sealed class FakeSqlServerTransaction(DbConnection connection, IsolationLevel level) : DbTransaction
{
    public bool Committed { get; private set; }

    public override IsolationLevel IsolationLevel => level;
    protected override DbConnection DbConnection => connection;
    public override void Commit() => Committed = true;
    public override void Rollback() { }
    protected override void Dispose(bool disposing) { }
}

internal sealed class FakeSqlServerCommand(DbConnection connection) : DbCommand
{
    private readonly FakeSqlServerParameterCollection parameters = new();

    public override string CommandText { get; set; } = "";
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection DbConnection { get; set; } = connection;
    protected override DbParameterCollection DbParameterCollection => parameters;
    protected override DbTransaction DbTransaction { get; set; } = null!;

    public override void Cancel() { }
    public override void Prepare() { }
    public override int ExecuteNonQuery() => 0;
    public override object? ExecuteScalar() => null;
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        new FakeSqlServerDataReader(((FakeSqlServerConnection)DbConnection).Owner!);
    protected override DbParameter CreateDbParameter() => new SqlParameter();

    protected override void Dispose(bool disposing) { }
}

internal sealed class FakeSqlServerParameterCollection : DbParameterCollection
{
    public readonly List<DbParameter> Items = [];

    public override int Count => Items.Count;
    public override object SyncRoot => ((System.Collections.ICollection)Items).SyncRoot;

    public override int Add(object value) { Items.Add((DbParameter)value); return Items.Count - 1; }
    public override void AddRange(Array values) { foreach (var value in values) Add(value); }
    public override void Clear() => Items.Clear();
    public override bool Contains(object value) => Items.Contains(value);
    public override bool Contains(string value) => IndexOf(value) >= 0;
    public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)Items).CopyTo(array, index);
    public override System.Collections.IEnumerator GetEnumerator() => Items.GetEnumerator();
    public override int IndexOf(object value) => Items.IndexOf((DbParameter)value);
    public override int IndexOf(string parameterName) =>
        Items.FindIndex(item => string.Equals(((SqlParameter)item).ParameterName, parameterName, StringComparison.Ordinal));
    public override void Insert(int index, object value) => Items.Insert(index, (DbParameter)value);
    public override void Remove(object value) => Items.Remove((DbParameter)value);
    public override void RemoveAt(int index) => Items.RemoveAt(index);
    public override void RemoveAt(string parameterName) => Items.RemoveAt(IndexOf(parameterName));
    protected override DbParameter GetParameter(int index) => Items[index];
    protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];
    protected override void SetParameter(int index, DbParameter value) => Items[index] = value;
    protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = value;
}

internal sealed class FakeSqlServerDataReader(FakeSqlServerConnectionFactory owner) : DbDataReader
{
    private readonly string[] columns = owner.Columns;
    private readonly object?[][] rows = owner.Rows;
    private int cursor = -1;

    public override int Depth => 0;
    public override int FieldCount => columns.Length;
    public override bool HasRows => rows.Length > 0;
    public override bool IsClosed => false;
    public override int RecordsAffected => 0;
    public override object this[int ordinal] => rows[cursor][ordinal] ?? DBNull.Value;
    public override object this[string name] => rows[cursor][GetOrdinal(name)] ?? DBNull.Value;

    public override bool Read()
    {
        cursor++;
        return cursor < rows.Length;
    }

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        if (owner.ReaderWaitsOnToken)
        {
            // The row never arrives: the run can only end through the command timeout.
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        return Read();
    }

    public override bool NextResult() => false;
    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal)!;
    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal)!;
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
    public override char GetChar(int ordinal) => (char)GetValue(ordinal)!;
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
    public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal)!;
    public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal)!;
    public override double GetDouble(int ordinal) => (double)GetValue(ordinal)!;
    public override System.Collections.IEnumerator GetEnumerator() =>
        Enumerable.Range(0, rows.Length).GetEnumerator();
    public override Type GetFieldType(int ordinal) => GetValue(ordinal)?.GetType() ?? typeof(object);
    public override float GetFloat(int ordinal) => (float)GetValue(ordinal)!;
    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal)!;
    public override short GetInt16(int ordinal) => (short)GetValue(ordinal)!;
    public override int GetInt32(int ordinal) => (int)GetValue(ordinal)!;
    public override long GetInt64(int ordinal) => (long)GetValue(ordinal)!;
    public override string GetName(int ordinal) => columns[ordinal];
    public override int GetOrdinal(string name)
    {
        for (var index = 0; index < columns.Length; index++)
        {
            if (string.Equals(columns[index], name, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        throw new IndexOutOfRangeException(name);
    }
    public override string GetString(int ordinal) => (string)GetValue(ordinal)!;
    public override object GetValue(int ordinal) => this[ordinal];
    public override int GetValues(object[] values)
    {
        for (var ordinal = 0; ordinal < columns.Length; ordinal++) values[ordinal] = GetValue(ordinal);
        return columns.Length;
    }
    public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
    protected override void Dispose(bool disposing) { }
}
