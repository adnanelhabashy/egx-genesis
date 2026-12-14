using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ISecretStore = EgxGenesis.Modules.Integrations.ISecretStore;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #246: the Admin registers, tests and rotates Data Sources. Credentials never reach a
/// row, an audit row or a response; a Test run refuses a production source, a write-capable
/// read-only account and an OpenBao outage.
/// </summary>
[Collection("Postgres")]
public sealed class DataSourcesApiTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task No_secret_in_definition_or_audit()
    {
        var secrets = new InMemorySecretStore();
        using var host = CreateHost(secrets);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();

        using var created = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources"), new
            {
                applicationId, key = "erp", name = "ERP", kind = "postgres", mode = "read_only",
                isProduction = false, secretReference = (string?)null, secret = "hunter2",
                allowedHosts = new[] { "db.internal:5432" }, settings = new { },
            });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("hunter2", body);
        Assert.Contains($"bao://secret/data/applications/{applicationId}/erp", body);

        // The row, the audit payload and every Definition carry no secret material.
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM integrations.data_sources WHERE application_id = $1 AND row_to_json(data_sources)::text LIKE '%hunter2%'",
            applicationId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'data_source.created' AND details->>'application' = $1",
            applicationId.ToString()));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE details->>'application' = $1 AND details::text LIKE '%hunter2%'",
            applicationId.ToString()));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definitions WHERE draft_content::text LIKE '%hunter2%'"));
        Assert.Equal("hunter2", await secrets.ResolveAsync(OpenBaoSecretStore.ReferenceFor(applicationId, "erp")));
    }

    [Fact]
    public async Task Admin_only_creates_data_sources()
    {
        var applicationId = Guid.NewGuid();

        // Anonymous: 401 before anything is validated or written.
        using (var anonymous = fixture.CreateBrowser())
        using (var denied = await anonymous.PostAsJsonAsync(
            new Uri(PlatformOrigin, "/api/admin/data-sources"), Request(applicationId)))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        // Authenticated without the platform-wide Admin role: 403, even with a CSRF token.
        using var host = CreateHost(new InMemorySecretStore());
        using var browser = fixture.CreateBrowser(host);
        // #358: the Data Sources Admin API lives on the platform domain.
        await LoginAsync(browser, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using (var denied = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources"), Request(applicationId)))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM integrations.data_sources WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Production_flag_blocks_test_run()
    {
        var secrets = new InMemorySecretStore();
        var probe = new StubProbe();
        using var host = CreateHost(secrets, probe);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "hunter2", isProduction: true);

        using var tested = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId });

        Assert.Equal(HttpStatusCode.Conflict, tested.StatusCode);
        Assert.Equal("production_source",
            JsonDocument.Parse(await tested.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        // Refused before the secret was resolved or any host was dialled.
        Assert.Equal(0, secrets.ResolveCalls);
        Assert.Empty(probe.Secrets);
    }

    [Fact]
    public async Task Outage_fails_closed()
    {
        var secrets = new InMemorySecretStore();
        var probe = new StubProbe();
        using var host = CreateHost(secrets, probe);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "hunter2");

        using (var healthy = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId }))
        {
            Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
            Assert.Equal("hunter2", Assert.Single(probe.Secrets));
        }

        secrets.Available = false;
        using var failed = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId });

        // Fail closed: 503, never a stale value, an empty credential or a configuration fallback.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal("secret_store_unavailable",
            JsonDocument.Parse(await failed.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        Assert.Single(probe.Secrets);
    }

    [Fact]
    public async Task Rotation_without_restart()
    {
        var secrets = new InMemorySecretStore();
        var probe = new StubProbe();
        using var host = CreateHost(secrets, probe);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "hunter2");

        using (var first = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId }))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal("hunter2", Assert.Single(probe.Secrets));
        }

        using (var rotated = await SendAdminAsync(browser, HttpMethod.Patch,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp"), new { applicationId, secret = "rotated" }))
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

        using var second = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        // The same Data Source resolves the new value; the reference never changed.
        Assert.Equal("rotated", probe.Secrets[^1]);
        Assert.Equal(OpenBaoSecretStore.ReferenceFor(applicationId, "erp"), secrets.Writes[^1].Reference);
        Assert.Equal("hunter2", secrets.Writes[0].Secret);
        Assert.Equal("rotated", secrets.Writes[^1].Secret);
    }

    [Fact]
    public async Task Read_only_write_refused()
    {
        var role = "egx_probe_" + Guid.NewGuid().ToString("N")[..12];
        const string password = "probe-dev-only";
        await AdminExecuteAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}'");
        await AdminExecuteAsync($"ALTER ROLE {role} SET default_transaction_read_only = on");
        try
        {
            var secrets = new InMemorySecretStore();
            using var host = CreateHost(secrets);
            using var browser = fixture.CreateBrowser(host);
            await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
            var applicationId = Guid.NewGuid();

            // A read-only account for the real probe: SELECT works, the write attempt is refused.
            var readOnly = $"Host=127.0.0.1;Port=5432;Username={role};Password={password};" +
                "Database=egx_genesis;Pooling=false;Timeout=5";
            await CreateAsync(browser, applicationId, readOnly, allowedHosts: ["127.0.0.1:5432"]);
            using (var tested = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId }))
            {
                Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
                var body = JsonDocument.Parse(await tested.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("ok", body.GetProperty("result").GetString());
                Assert.True(body.GetProperty("writesRefused").GetBoolean());
            }

            // A read_write source only has to be reachable; writesRefused is false.
            await CreateAsync(browser, applicationId, readOnly, key: "erp-write", mode: "read_write",
                allowedHosts: ["127.0.0.1:5432"]);
            using var write = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/data-sources/erp-write/test"), new { applicationId });
            Assert.Equal(HttpStatusCode.OK, write.StatusCode);
            var writeBody = JsonDocument.Parse(await write.Content.ReadAsStringAsync()).RootElement;
            Assert.False(writeBody.GetProperty("writesRefused").GetBoolean());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await AdminExecuteAsync($"DROP ROLE IF EXISTS {role}");
        }
    }

    private static async Task CreateAsync(HttpClient browser, Guid applicationId, string secret,
        string key = "erp", string mode = "read_only", bool isProduction = false,
        string[]? allowedHosts = null)
    {
        using var response = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources"), new
            {
                applicationId, key, name = "ERP", kind = "postgres", mode, isProduction,
                allowedHosts = allowedHosts ?? new[] { "db.internal:5432" }, secret, settings = new { },
            });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static object Request(Guid applicationId) => new
    {
        applicationId, key = "erp", name = "ERP", kind = "postgres", mode = "read_only",
        isProduction = false, secret = "hunter2", allowedHosts = new[] { "db.internal:5432" },
        settings = new { },
    };

    private WebApplicationFactory<Program> CreateHost(InMemorySecretStore secrets, StubProbe? probe = null) =>
        fixture.CreateHost().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ISecretStore>(secrets);
            if (probe is not null) services.AddSingleton<IDataSourceProbe>(probe);
        }));

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAdminAsync(
        HttpClient browser, HttpMethod method, Uri url, object body)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task AdminExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

