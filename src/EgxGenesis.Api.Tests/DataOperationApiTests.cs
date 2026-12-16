using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>#93: the Data Operation Test action runs against a non-production Data Source,
/// requires a Creator/Reviewer of the Application, caps rows at 20 and is audited with input
/// names only.</summary>
[Collection("Postgres")]
public sealed class DataOperationApiTests(DataOperationApiFixture fixture, SharedTablesFixture _)
    : IClassFixture<DataOperationApiFixture>, IClassFixture<SharedTablesFixture>
{
    [Fact]
    public async Task Production_source_refused()
    {
        fixture.Connector.Reset();
        var (applicationId, key) = await SeedAsync(isProduction: true);
        using var client = await ClientAsync("creator");

        using var response = await client.PostAsJsonAsync(
            $"/api/admin/applications/{applicationId}/data-operations/{key}/run",
            new { inputs = new { status = "open" } });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("production_source_refused", body.GetProperty("code").GetString());
        Assert.Equal(0, fixture.Connector.Calls);
    }

    [Fact]
    public async Task Test_run_requires_creator_and_is_audited()
    {
        fixture.Connector.Reset();
        fixture.Connector.Respond = (_, _) => OperationResult.Ok(
        [
            new Dictionary<string, object?> { ["id"] = "a1", ["status"] = "open" },
        ]);
        var (applicationId, key) = await SeedAsync(isProduction: false);

        // Anonymous callers are refused before anything runs.
        using (var anonymous = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
               {
                   BaseAddress = new Uri("https://egx.test"),
               }))
        using (var denied = await anonymous.PostAsJsonAsync(
                   $"/api/admin/applications/{applicationId}/data-operations/{key}/run",
                   new { inputs = new { status = "open" } }))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        // An authenticated caller without Creator or Reviewer gets 403 creator_required.
        using (var outsider = await ClientAsync("outsider"))
        using (var denied = await outsider.PostAsJsonAsync(
                   $"/api/admin/applications/{applicationId}/data-operations/{key}/run",
                   new { inputs = new { status = "open" } }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var body = JsonDocument.Parse(await denied.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("creator_required", body.GetProperty("code").GetString());
        }
        Assert.Equal(0, fixture.Connector.Calls);

        using var creator = await ClientAsync("creator");
        using var response = await creator.PostAsJsonAsync(
            $"/api/admin/applications/{applicationId}/data-operations/{key}/run",
            new { inputs = new { status = "open" } });

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Ok", result.GetProperty("outcome").GetString());
        Assert.Equal(1, result.GetProperty("rowCount").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal("a1", result.GetProperty("rows")[0].GetProperty("id").GetString());
        Assert.Equal(1, fixture.Connector.Calls);
        Assert.Equal(20, fixture.Connector.Operation!.MaxRows);
        Assert.Equal("open", fixture.Connector.Input!["status"]);

        var details = await AuditDetailsAsync(applicationId);
        using var document = JsonDocument.Parse(details);
        var root = document.RootElement;
        Assert.Equal(applicationId.ToString(), root.GetProperty("application").GetString());
        Assert.Equal(key, root.GetProperty("key").GetString());
        Assert.Equal(DataOperationApiFixture.CreatorUserId.ToString(), root.GetProperty("actor").GetString());
        Assert.Equal("read_only", root.GetProperty("mode").GetString());
        Assert.Equal("status", root.GetProperty("inputs").GetString());
        Assert.Equal("Ok", root.GetProperty("outcome").GetString());
        // Never the input value.
        Assert.DoesNotContain("open", details);
    }

    [Fact]
    public async Task Row_cap()
    {
        fixture.Connector.Reset();
        fixture.Connector.Respond = (operation, _) => OperationResult.Ok(
            Enumerable.Range(1, operation.MaxRows + 1)
                .Select(index => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["id"] = "row-" + index,
                })
                .ToArray());
        var (applicationId, key) = await SeedAsync(isProduction: false, maxRows: 100);
        using var creator = await ClientAsync("creator");

        using var response = await creator.PostAsJsonAsync(
            $"/api/admin/applications/{applicationId}/data-operations/{key}/run",
            new { inputs = new { status = "open" } });

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(20, result.GetProperty("rowCount").GetInt32());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(20, result.GetProperty("rows").GetArrayLength());
        Assert.Equal(20, fixture.Connector.Operation!.MaxRows);
    }

    private async Task<(Guid ApplicationId, string Key)> SeedAsync(bool isProduction, int maxRows = 100)
    {
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var dataSources = fixture.Factory.Services.GetRequiredService<IDataSources>();
        var application = (await applications.CreateAsync("do-api-" + Guid.NewGuid().ToString("N")[..12],
            "Data Operation API"))!;
        await access.GrantMembershipAsync(application.Id, DataOperationApiFixture.CreatorUserId,
            creator: true, reviewer: false);
        var key = "orders-" + Guid.NewGuid().ToString("N")[..8];
        var sourceKey = "source-" + Guid.NewGuid().ToString("N")[..8];
        var content =
            $$"""
            {"dataSource":"{{sourceKey}}","kind":"sql",
             "sql":"select id, status from orders where status = :status limit 20",
             "inputs":[{"name":"status","type":"string"}],
             "outputs":[{"name":"id","type":"string","column":"id"}],
             "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":{{maxRows}}}
            """;
        await applications.SaveDraftAsync(application.Id, DataOperationApiFixture.CreatorUserId,
            DefinitionKind.DataOperation, key, content, 0);
        await dataSources.CreateAsync(application.Id, DataOperationApiFixture.AdminUserId,
            new CreateDataSourceRequest(sourceKey, "Orders", "postgres", "read_only", isProduction,
                "bao://secret/data/applications/" + application.Id + "/" + sourceKey,
                ["db.internal:5432"], null,
                """{"host":"db.internal","port":5432,"database":"egx_genesis","username":"egx_integrations"}"""));
        return (application.Id, key);
    }

    private async Task<HttpClient> ClientAsync(string role)
    {
        var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://egx.test"),
        });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/bff/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf.GetProperty("token").GetString());
        return client;
    }

    private static async Task<string> AuditDetailsAsync(Guid applicationId)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT details::text FROM audit.audit_records
            WHERE event_type = 'data_operation.tested' AND details->>'application' = $1
            ORDER BY seq DESC LIMIT 1
            """, connection);
        command.Parameters.AddWithValue(applicationId.ToString());
        return (string)(await command.ExecuteScalarAsync())!;
    }
}

public sealed class DataOperationApiFixture : IAsyncLifetime
{
    public static readonly Guid AdminUserId = Guid.Parse("93939393-0000-0000-0000-000000000001");
    public static readonly Guid CreatorUserId = Guid.Parse("93939393-0000-0000-0000-000000000002");
    public static readonly Guid OutsiderUserId = Guid.Parse("93939393-0000-0000-0000-000000000003");

    public RecordingConnector Connector { get; } = new();
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Factory = new DataOperationApiFactory(Connector);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await Factory.DisposeAsync();

    private sealed class DataOperationApiFactory(RecordingConnector connector) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = "http://127.0.0.1:9/realms/test",
                    ["Auth:ClientId"] = "test",
                    ["Auth:ClientSecret"] = "test",
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["Platform:Domain"] = "egx.test",
                    ["Platform:StudioUrl"] = "",
                    ["Platform:RuntimeAudience"] = "egx-api",
                    ["Platform:InternalClient:ClientSecret"] = "test-internal",
                    ["Access:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("access"),
                    ["Applications:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("applications"),
                    ["Applications:AppConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Records:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("records"),
                    ["Workflows:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("workflows"),
                    ["Audit:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("audit"),
                    ["Audit:ReaderConnectionString"] = AuditFixture.ReaderConnectionString,
                    ["Endpoints:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Integrations:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("integrations"),
                    ["Integrations:OpenBao:Url"] = "http://127.0.0.1:9",
                    ["Integrations:OpenBao:Token"] = "test",
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<AuthenticationOptions>(options =>
                    options.SchemeMap[CookieAuthenticationDefaults.AuthenticationScheme].HandlerType =
                        typeof(TestAuthHandler));
                services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Sql, (_, _) => connector);
            });
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            if (string.IsNullOrEmpty(role)) return Task.FromResult(AuthenticateResult.NoResult());
            var (userId, name, admin) = role switch
            {
                "admin" => (AdminUserId, "admin", true),
                "creator" => (CreatorUserId, "creator", false),
                "outsider" => (OutsiderUserId, "outsider", false),
                _ => (Guid.Empty, "unknown", false),
            };
            var claims = new List<Claim>
            {
                new("sub", userId.ToString()),
                new("preferred_username", name),
            };
            if (admin) claims.Add(new Claim("groups", DesignTimeAuthorization.AdminGroup));
            var ticket = new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}

public sealed class RecordingConnector : IDataSourceConnector
{
    public int Calls { get; private set; }
    public DataOperation? Operation { get; private set; }
    public IReadOnlyDictionary<string, object?>? Input { get; private set; }
    public Func<DataOperation, IReadOnlyDictionary<string, object?>, OperationResult> Respond { get; set; } =
        (_, _) => OperationResult.Ok([]);

    public void Reset()
    {
        Calls = 0;
        Operation = null;
        Input = null;
        Respond = (_, _) => OperationResult.Ok([]);
    }

    public Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        Calls++;
        Operation = operation;
        Input = input;
        return Task.FromResult(Respond(operation, input));
    }
}
