using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Api.Tests;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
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

public sealed class AuditActionFixture : IAsyncLifetime
{
    public static readonly Guid AdminUserId = Guid.Parse("18100000-0000-0000-0000-000000000001");
    public static readonly Guid ReviewerUserId = Guid.Parse("18100000-0000-0000-0000-000000000002");
    public string DatabaseName { get; } = $"egx_p181_{Guid.NewGuid():N}";
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public string AdminConnectionString => WithDatabase(PostgresTestSettings.AdminConnectionString);
    public string DeployConnectionString => WithDatabase(PostgresTestSettings.DeployConnectionString);

    private string WithDatabase(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Database = DatabaseName }.ConnectionString;

    public string ConnectionStringFor(string module) =>
        WithDatabase(ModuleSchemaFixture.ConnectionStringFor(module));

    private static string ConnectionStringFor(string database, string module) =>
        new NpgsqlConnectionStringBuilder(ModuleSchemaFixture.ConnectionStringFor(module))
        {
            Database = database,
        }.ConnectionString;

    public async Task InitializeAsync()
    {
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {DatabaseName}", admin);
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await PostgresBootstrap.ApplyAsync(DatabaseName);
            await EgxGenesis.Worker.MigrationRunner.ApplyAsync(DeployConnectionString);
            Factory = CreateFactory();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public WebApplicationFactory<Program> CreateFactory(IReadOnlyDictionary<string, string?>? overrides = null,
        HttpMessageHandler? refreshHandler = null) =>
        CreateFactory(DatabaseName, overrides, refreshHandler);

    internal static WebApplicationFactory<Program> CreateFactory(string database,
        IReadOnlyDictionary<string, string?>? overrides = null, HttpMessageHandler? refreshHandler = null) =>
        new AuditApiFactory(database, overrides, refreshHandler);

    internal static async Task<HttpClient> CreateClientAsync(WebApplicationFactory<Program> factory, string role)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://egx.test"),
        });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/bff/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf.GetProperty("token").GetString());
        return client;
    }

    internal static Task<HttpResponseMessage> SendActionAsync(
        HttpClient client, string action, string slug, Guid userId, int releaseNo = 1) => action switch
        {
            "publish" or "data-model" => client.PostAsync($"/api/design/applications/{slug}/publish", content: null),
            "rollback" => client.PostAsJsonAsync($"/api/design/applications/{slug}/rollback",
                new { releaseNo, reason = "audited rollback" }),
            "membership" => client.PutAsJsonAsync($"/api/admin/applications/{slug}/memberships/{userId}",
                new { creator = true, reviewer = true }),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

    public async Task<SeededApp> SeedApplicationWithReleaseAsync(int activeRelease)
    {
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        var applications = Factory.Services.GetRequiredService<IApplications>();
        var app = (await applications.CreateAsync(slug, "Audited Action"))!;
        await Factory.Services.GetRequiredService<IAccess>().GrantMembershipAsync(
            app.Id, ReviewerUserId, creator: true, reviewer: true);
        for (var i = 1; i <= activeRelease; i++)
        {
            await applications.SaveDraftAsync(app.Id, AdminUserId, DefinitionKind.Form, "main",
                FormSchema($"v{i}"), i - 1);
            Assert.NotNull(await applications.PublishAsync(
                app.Id, AdminUserId, "admin", await applications.GetChangedDraftsAsync(app.Id), []));
        }
        return new SeededApp(app.Id, slug, activeRelease, await CountReleasesAsync(app.Id));
    }

    public async Task InstallFailingAuditTriggerAsync()
    {
        await ExecuteAsync(
            """
            CREATE OR REPLACE FUNCTION audit.test_fail_append() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'audit unavailable in test';
            END $$;
            DROP TRIGGER IF EXISTS test_fail_audit ON audit.audit_records;
            CREATE CONSTRAINT TRIGGER test_fail_audit AFTER INSERT ON audit.audit_records
                FOR EACH ROW EXECUTE FUNCTION audit.test_fail_append();
            """);
    }

    public Task RemoveFailingAuditTriggerAsync() => ExecuteAsync(
        "DROP TRIGGER IF EXISTS test_fail_audit ON audit.audit_records; DROP FUNCTION IF EXISTS audit.test_fail_append();");

    public Task<long> MaxAuditSeqAsync() => ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

    public async Task<long> CountReleasesAsync(Guid applicationId) =>
        await ScalarAsync<long>("SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId);

    public async Task<int?> ActiveReleaseAsync(Guid applicationId) =>
        await ScalarAsync<int?>("SELECT active_release FROM applications.applications WHERE id = $1", applicationId);

    public async Task<long> CountAuditAsync(string eventType) =>
        await ScalarAsync<long>("SELECT count(*) FROM audit.audit_records WHERE event_type = $1", eventType);

    public async Task<T> ScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)value;
    }

    public async Task<List<(string EventType, string Actor, string? Application, string? Release, string? Previous)>> AuditRowsAsync(long afterSeq = 0)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'application', details->>'release', details->>'previous'
            FROM audit.audit_records WHERE seq > $1 ORDER BY seq
            """, conn);
        cmd.Parameters.AddWithValue(afterSeq);
        var rows = new List<(string, string, string?, string?, string?)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        return rows;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null)
            await Factory.DisposeAsync();
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    internal static string FormSchema(string marker) => $$"""
        {"display":"form","components":[{"type":"textfield","key":"name","label":"{{marker}}"}]}
        """;

    public sealed record SeededApp(Guid Id, string Slug, int ActiveRelease, long ReleasesBefore);

    internal sealed class AuditApiFactory(
        string database, IReadOnlyDictionary<string, string?>? overrides, HttpMessageHandler? refreshHandler)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = "http://127.0.0.1:9/realms/test",
                    ["Auth:ClientId"] = "test",
                    ["Auth:ClientSecret"] = "test",
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["Platform:Domain"] = "egx.test",
                    ["Platform:StudioUrl"] = "",
                    ["Platform:RuntimeAudience"] = "egx-api",
                    ["Platform:InternalClient:ClientSecret"] = "test-internal",
                    ["Access:ConnectionString"] = ConnectionStringFor(database, "access"),
                    ["Applications:ConnectionString"] = ConnectionStringFor(database, "applications"),
                    ["Applications:AppConnectionString"] = ConnectionStringFor(database, "app"),
                    ["Records:ConnectionString"] = ConnectionStringFor(database, "records"),
                    ["Workflows:ConnectionString"] = ConnectionStringFor(database, "workflows"),
                    ["Audit:ConnectionString"] = ConnectionStringFor(database, "audit"),
                };
                foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
                    settings[key] = value;
                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<AuthenticationOptions>(options =>
                    options.SchemeMap[CookieAuthenticationDefaults.AuthenticationScheme].HandlerType =
                        typeof(TestAuthHandler));
                if (refreshHandler is not null)
                {
                    services.AddHttpClient(nameof(ReleaseRefreshClient))
                        .ConfigurePrimaryHttpMessageHandler(() => refreshHandler);
                    // #89: the client mints a platform-internal token before refreshing.
                    services.AddHttpClient(nameof(PlatformInternalTokens))
                        .ConfigurePrimaryHttpMessageHandler(() => new AuditedActionTests.PlatformTokenHandler());
                }
            });
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var admin = Context.Request.Headers["X-Test-Role"] != "reviewer";
            var claims = new List<Claim>
            {
                new("sub", (admin ? AdminUserId : ReviewerUserId).ToString()),
                new("preferred_username", admin ? "admin" : "reviewer"),
            };
            if (admin)
                claims.Add(new Claim("groups", DesignTimeAuthorization.AdminGroup));
            var ticket = new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}

[Collection("Postgres")]
public sealed class AuditedActionTests(AuditActionFixture db) : IClassFixture<AuditActionFixture>
{
    [Theory]
    [InlineData("publish")]
    [InlineData("rollback")]
    [InlineData("membership")]
    [InlineData("data-model")]
    public async Task Action_rolls_back_when_audit_fails(string action)
    {
        var app = await db.SeedApplicationWithReleaseAsync(activeRelease: action == "data-model" ? 0 : 2);
        var userId = Guid.NewGuid();
        if (action == "data-model")
        {
            var applications = db.Factory.Services.GetRequiredService<IApplications>();
            await applications.SaveDraftAsync(app.Id, AuditActionFixture.AdminUserId, DefinitionKind.DataModel,
                "Disclosure", """{"fields":[{"name":"amount","type":"number"}]}""", 0);
        }

        await db.InstallFailingAuditTriggerAsync();
        try
        {
            using var client = await CreateClientAsync(db.Factory, action == "membership" ? "admin" : "reviewer");
            using var response = await SendActionAsync(client, action, app.Slug, userId);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("audit_unavailable", body.GetProperty("title").GetString());
            Assert.Equal(500, body.GetProperty("status").GetInt32());
            Assert.DoesNotContain("audit unavailable in test", body.GetRawText());

            Assert.Equal(app.ReleasesBefore, await db.CountReleasesAsync(app.Id));
            Assert.Equal(app.ActiveRelease == 0 ? null : app.ActiveRelease, await db.ActiveReleaseAsync(app.Id));
            switch (action)
            {
                case "rollback":
                    Assert.Equal(0L, await db.CountAuditAsync("release.rolled_back"));
                    break;
                case "membership":
                    Assert.Equal(0L, await db.ScalarAsync<long>(
                        "SELECT count(*) FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
                        app.Id, userId));
                    Assert.Equal(0L, await db.CountAuditAsync("membership.granted"));
                    break;
                case "data-model":
                    Assert.Equal(0L, await db.ScalarAsync<long>(
                        "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1", app.Id));
                    break;
            }
        }
        finally
        {
            await db.RemoveFailingAuditTriggerAsync();
        }
    }

    [Fact]
    public async Task Actions_write_exactly_one_audit_row()
    {
        var app = await db.SeedApplicationWithReleaseAsync(activeRelease: 2);
        var marker = await db.MaxAuditSeqAsync();
        var userId = Guid.NewGuid();
        using var reviewer = await CreateClientAsync(db.Factory, "reviewer");
        using var admin = await CreateClientAsync(db.Factory, "admin");

        using (var published = await SendActionAsync(reviewer, "publish", app.Slug, userId))
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        using (var rolledBack = await SendActionAsync(reviewer, "rollback", app.Slug, userId))
            Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        using (var granted = await SendActionAsync(admin, "membership", app.Slug, userId))
            Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
        await db.Factory.Services.GetRequiredService<IApplications>().SaveDraftAsync(
            app.Id, AuditActionFixture.AdminUserId, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number"}]}""", 0);
        using (var modelPublished = await SendActionAsync(reviewer, "data-model", app.Slug, userId))
            Assert.Equal(HttpStatusCode.OK, modelPublished.StatusCode);

        var rows = await db.AuditRowsAsync(marker);
        Assert.Equal(["release.published", "release.rolled_back", "membership.granted", "release.published"],
            rows.Select(row => row.EventType));
        Assert.Equal(AuditActionFixture.ReviewerUserId.ToString(), rows[0].Actor);
        Assert.Equal(AuditActionFixture.ReviewerUserId.ToString(), rows[1].Actor);
        Assert.Equal("3", rows[1].Previous);
        Assert.Equal(AuditActionFixture.AdminUserId.ToString(), rows[2].Actor);
    }

    [Fact]
    public async Task Concurrent_rollbacks_record_previous()
    {
        var app = await db.SeedApplicationWithReleaseAsync(activeRelease: 3);
        using var first = await CreateClientAsync(db.Factory, "reviewer");
        using var second = await CreateClientAsync(db.Factory, "reviewer");

        var one = await SendActionAsync(first, "rollback", app.Slug, Guid.Empty, releaseNo: 1);
        var two = await SendActionAsync(second, "rollback", app.Slug, Guid.Empty, releaseNo: 2);
        using (one)
        using (two)
        {
            Assert.Equal(HttpStatusCode.OK, one.StatusCode);
            Assert.Equal(HttpStatusCode.OK, two.StatusCode);
        }

        var rollbacks = (await db.AuditRowsAsync()).Where(row => row.EventType == "release.rolled_back").ToList();
        Assert.Equal(2, rollbacks.Count);
        Assert.Equal(
            new (string, string)[] { ("1", "3"), ("2", "1") },
            rollbacks.Select(row => (row.Release!, row.Previous!)).OrderBy(pair => pair.Item1));
        Assert.Equal(2, await db.ActiveReleaseAsync(app.Id));
    }

    [Fact]
    public async Task Refresh_after_commit()
    {
        var app = await db.SeedApplicationWithReleaseAsync(activeRelease: 1);
        var marker = await db.MaxAuditSeqAsync();
        (int? Active, int Audited)? seenAtRefresh = null;
        var stub = new DelegateHandler(async () =>
        {
            var rows = await db.AuditRowsAsync(marker);
            seenAtRefresh = (await db.ActiveReleaseAsync(app.Id), rows.Count(row => row.EventType == "release.published"));
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });
        await using var host = db.CreateFactory(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = "http://127.0.0.1:9",
        }, stub);
        using var client = await CreateClientAsync(host, "reviewer");
        await db.Factory.Services.GetRequiredService<IApplications>().SaveDraftAsync(
            app.Id, AuditActionFixture.AdminUserId, DefinitionKind.Form, "main",
            AuditActionFixture.FormSchema("v2"), 1);

        using var response = await SendActionAsync(client, "publish", app.Slug, Guid.Empty);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal((2, 1), seenAtRefresh); // the refresh only ever observes a committed Release + audit row
        Assert.Equal(2, await db.ActiveReleaseAsync(app.Id));
        Assert.Single(await db.AuditRowsAsync(marker));
    }

    private static Task<HttpClient> CreateClientAsync(WebApplicationFactory<Program> factory, string role) =>
        AuditActionFixture.CreateClientAsync(factory, role);

    private static Task<HttpResponseMessage> SendActionAsync(
        HttpClient client, string action, string slug, Guid userId, int releaseNo = 1) =>
        AuditActionFixture.SendActionAsync(client, action, slug, userId, releaseNo);

    internal sealed class PlatformTokenHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { access_token = "test-internal", expires_in = 300 }),
        });
    }

    private sealed class DelegateHandler(Func<Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond();
    }
}
