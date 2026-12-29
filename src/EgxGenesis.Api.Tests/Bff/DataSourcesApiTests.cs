using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using EgxGenesis.Modules.Applications;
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
                allowedHosts = new[] { "db.internal:5432" }, settings = PostgresSettings(),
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
            var settings = PostgresSettings("127.0.0.1", role);
            await CreateAsync(browser, applicationId, password, allowedHosts: ["127.0.0.1/32"], settings: settings);
            using (var tested = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId }))
            {
                Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
                var body = JsonDocument.Parse(await tested.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("ok", body.GetProperty("result").GetString());
                Assert.True(body.GetProperty("writesRefused").GetBoolean());
            }

            // A read_write source only has to be reachable; writesRefused is false.
            await CreateAsync(browser, applicationId, password, key: "erp-write", mode: "read_write",
                allowedHosts: ["127.0.0.1/32"], settings: settings);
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

    // #485: every kind is checked by the parser its connector uses; a refusal writes nothing.
    [Fact]
    public async Task Settings_are_checked_per_kind()
    {
        var secrets = new InMemorySecretStore();
        using var host = CreateHost(secrets);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();

        Task<HttpResponseMessage> Create(string kind, string key, string settings) =>
            SendAdminAsync(browser, HttpMethod.Post, new Uri(PlatformOrigin, "/api/admin/data-sources"), new
            {
                applicationId, key, name = "Source", kind, mode = "read_only", isProduction = false,
                secret = "hunter2", allowedHosts = new[] { "db.internal" },
                settings = JsonDocument.Parse(settings).RootElement,
            });

        (string Kind, string Settings)[] valid =
        [
            ("postgres", """{"host":"db.internal","port":5432,"database":"erp","username":"reader"}"""),
            ("oracle", """{"host":"db.internal","port":1521,"database":"ERP","username":"reader"}"""),
            ("sqlserver", """{"server":"db.internal","port":1433,"database":"erp","username":"reader"}"""),
            ("rest", """{"host":"api.internal","scheme":"https","port":443,"basePath":"/v1","authHeader":"X-Api-Key","authScheme":""}"""),
            ("smtp", """{"host":"mail.internal","port":25,"from":"noreply@egx.test","username":"relay","allowedRecipientDomains":["egx.test"]}"""),
        ];
        foreach (var (kind, settings) in valid)
        {
            using var created = await Create(kind, kind, settings);
            Assert.True(created.StatusCode == HttpStatusCode.Created, $"{kind}: {created.StatusCode}");
        }
        Assert.Equal(valid.Length, secrets.Writes.Count);

        (string Kind, string Settings)[] invalid =
        [
            // Missing or empty settings.
            ("postgres", "{}"),
            ("postgres", "null"),
            ("postgres", "[]"),
            ("postgres", """{"port":5432,"database":"erp","username":"reader"}"""),
            ("oracle", """{"host":"db.internal","port":1521,"username":"reader"}"""),
            ("sqlserver", """{"host":"db.internal","port":1433,"database":"erp","username":"reader"}"""),
            ("rest", """{"host":"api.internal","port":443}"""),
            ("smtp", """{"host":"mail.internal","port":25,"username":"relay"}"""),
            // Wrong types, including on the keys the parsers treat as optional.
            ("postgres", """{"host":"db.internal","port":"5432","database":"erp","username":"reader"}"""),
            ("postgres", """{"host":5,"port":5432,"database":"erp","username":"reader"}"""),
            ("oracle", """{"host":"db.internal","port":99999,"database":"ERP","username":"reader"}"""),
            ("sqlserver", """{"server":"db.internal","port":true,"database":"erp","username":"reader"}"""),
            ("rest", """{"host":"api.internal","scheme":"https","port":443,"basePath":{"password":"hunter2"}}"""),
            ("smtp", """{"host":"mail.internal","port":25,"from":"noreply@egx.test","username":"relay","allowedRecipientDomains":"egx.test"}"""),
            ("smtp", """{"host":"mail.internal","port":25,"from":"noreply@egx.test","username":"relay","allowedRecipientDomains":[{"password":"hunter2"}]}"""),
            // A key the kind does not define: a pasted credential is never stored.
            ("postgres", """{"host":"db.internal","port":5432,"database":"erp","username":"reader","password":"hunter2"}"""),
            ("oracle", """{"host":"db.internal","port":1521,"database":"ERP","username":"reader","password":"hunter2"}"""),
            ("sqlserver", """{"server":"db.internal","port":1433,"database":"erp","username":"reader","Password":"hunter2"}"""),
            ("rest", """{"host":"api.internal","scheme":"https","port":443,"token":"hunter2"}"""),
            ("smtp", """{"host":"mail.internal","port":25,"from":"noreply@egx.test","username":"relay","password":"hunter2"}"""),
            // An unknown kind.
            ("mysql", """{"host":"db.internal","port":3306,"database":"erp","username":"reader"}"""),
            ("Postgres", """{"host":"db.internal","port":5432,"database":"erp","username":"reader"}"""),
        ];
        foreach (var (kind, settings) in invalid)
        {
            using var refused = await Create(kind, "refused", settings);
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{kind} {settings}: {refused.StatusCode}");
            Assert.Equal("invalid_data_source", await ErrorAsync(refused));
        }
        Assert.Equal((long)valid.Length, await AdminScalarAsync<long>(
            "SELECT count(*) FROM integrations.data_sources WHERE application_id = $1", applicationId));
        Assert.Equal(valid.Length, secrets.Writes.Count);
    }

    [Fact]
    public async Task Patch_changes_settings_and_keeps_them_when_left_out()
    {
        var secrets = new InMemorySecretStore();
        using var host = CreateHost(secrets);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "hunter2");

        Task<HttpResponseMessage> Patch(string key, object body) =>
            SendAdminAsync(browser, HttpMethod.Patch, new Uri(PlatformOrigin, $"/api/admin/data-sources/{key}"), body);
        Task<string> StoredHost() => AdminScalarAsync<string>(
            "SELECT settings->>'host' FROM integrations.data_sources WHERE application_id = $1 AND key = 'erp'",
            applicationId);

        using (var changed = await Patch("erp", new
               {
                   applicationId, settings = PostgresSettings("moved.internal"),
                   allowedHosts = new[] { "moved.internal" },
               }))
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("moved.internal", await StoredHost());

        using (var renamed = await Patch("erp", new { applicationId, name = "Renamed" }))
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("moved.internal", await StoredHost());

        // A refused PATCH writes nothing at all, not even the fields and secret beside the settings.
        using (var refused = await Patch("erp", new
               {
                   applicationId, name = "Not saved", secret = "not-saved",
                   settings = new { host = "x.internal", port = 5432, database = "erp", username = "r", password = "hunter2" },
               }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("invalid_data_source", await ErrorAsync(refused));
        }
        Assert.Equal("moved.internal", await StoredHost());
        Assert.Equal("Renamed", await AdminScalarAsync<string>(
            "SELECT name FROM integrations.data_sources WHERE application_id = $1", applicationId));
        Assert.Single(secrets.Writes);

        // The audit row says that the source changed, never to what.
        Assert.Equal(2L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'data_source.updated' AND details->>'application' = $1",
            applicationId.ToString()));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE details->>'application' = $1 AND (details::text LIKE '%moved.internal%' OR details::text LIKE '%hunter2%')",
            applicationId.ToString()));

        // A row stored with another kind still lists, but its settings cannot be edited.
        await SetKindAsync(applicationId, "legacy");
        using (var refused = await Patch("erp", new { applicationId, settings = PostgresSettings() }))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var listed = await browser.GetAsync(
            new Uri(PlatformOrigin, $"/api/admin/data-sources?applicationId={applicationId}"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.Contains("\"legacy\"", await listed.Content.ReadAsStringAsync());
    }

    // The issue's main proof: one source, made as the screen makes it, passes Test and then
    // serves a Data Operation through the real connector.
    [Fact]
    public async Task Created_source_tests_and_runs_a_data_operation()
    {
        var role = "egx_probe_" + Guid.NewGuid().ToString("N")[..12];
        const string password = "probe-dev-only";
        await AdminExecuteAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}'");
        await AdminExecuteAsync($"ALTER ROLE {role} SET default_transaction_read_only = on");
        try
        {
            using var host = CreateHost(new InMemorySecretStore());
            using var browser = fixture.CreateBrowser(host);
            await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
            var applications = host.Services.GetRequiredService<IApplications>();
            var adminId = await LookupRouteTests.SubOfAsync(AdminUsername);
            var application = (await applications.CreateAsync("ds-" + Guid.NewGuid().ToString("N")[..12], "Sources"))!;
            await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.DataOperation, "whoami",
                """
                {"dataSource":"erp","kind":"sql","sql":"select current_user::text as account","inputs":[],
                 "outputs":[{"name":"account","type":"string","column":"account"}],
                 "readOnly":true,"idempotent":true,"timeoutSeconds":10,"maxRows":5}
                """, 0);
            await CreateAsync(browser, application.Id, password, allowedHosts: ["127.0.0.1/32"],
                settings: PostgresSettings("127.0.0.1", role));

            using var tested = await TestAsync(browser, application.Id);
            Assert.True(tested.StatusCode == HttpStatusCode.OK, await tested.Content.ReadAsStringAsync());

            using var run = await SendAdminAsync(browser, HttpMethod.Post, new Uri(PlatformOrigin,
                $"/api/admin/applications/{application.Id}/data-operations/whoami/run"), new { inputs = new { } });
            var text = await run.Content.ReadAsStringAsync();
            Assert.True(run.StatusCode == HttpStatusCode.OK, text);
            var body = JsonDocument.Parse(text).RootElement;
            Assert.True(body.GetProperty("outcome").GetString() == "Ok", text);
            Assert.Equal(role, body.GetProperty("rows")[0].GetProperty("account").GetString());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await AdminExecuteAsync($"DROP ROLE IF EXISTS {role}");
        }
    }

    [Fact]
    public async Task Test_refuses_a_host_that_is_not_allowed_before_connecting()
    {
        // A listener that would see any connection attempt.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var host = CreateHost(new InMemorySecretStore());
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        // host:port is not enough for a loopback address: the guard wants an IP or a range (#247).
        await CreateAsync(browser, applicationId, "hunter2", allowedHosts: ["10.0.0.0/24", $"127.0.0.1:{port}"],
            settings: new { host = "127.0.0.1", port, database = "erp", username = "reader" });

        using var tested = await TestAsync(browser, applicationId);

        Assert.Equal(HttpStatusCode.Conflict, tested.StatusCode);
        Assert.Equal("host_not_allowed", await ErrorAsync(tested));
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Test_connects_to_the_address_the_guard_returned()
    {
        // The name resolves nowhere: only the guard's address can reach the database. The account
        // can write, so a read-only source is refused.
        var guard = new FakeEgressGuard(IPAddress.Loopback);
        using var plain = CreateHost(new InMemorySecretStore());
        using var host = plain.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IEgressGuard>(guard)));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "egx-integrations-dev-only",
            settings: PostgresSettings("db.invalid", "egx_integrations"));

        using var tested = await TestAsync(browser, applicationId);

        Assert.Equal(HttpStatusCode.Conflict, tested.StatusCode);
        Assert.Equal("writable_account", await ErrorAsync(tested));
        Assert.Equal(new Uri("tcp://db.invalid:5432"), Assert.Single(guard.CheckedUris));
    }

    [Fact]
    public async Task Test_of_another_kind_resolves_no_secret()
    {
        var secrets = new InMemorySecretStore();
        var probe = new StubProbe();
        using var host = CreateHost(secrets, probe);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "hunter2");

        foreach (var kind in new[] { "oracle", "sqlserver", "rest", "smtp", "legacy" })
        {
            await SetKindAsync(applicationId, kind);
            using var tested = await TestAsync(browser, applicationId);
            Assert.Equal(HttpStatusCode.Conflict, tested.StatusCode);
            Assert.Equal("test_not_supported", await ErrorAsync(tested));
        }
        Assert.Equal(0, secrets.ResolveCalls);
        Assert.Empty(probe.Secrets);
    }

    // Every source the old screen made has settings {}: Test says so instead of "unreachable".
    [Fact]
    public async Task Test_of_a_source_without_settings_says_so()
    {
        using var host = CreateHost(new InMemorySecretStore());
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var applicationId = Guid.NewGuid();
        await CreateAsync(browser, applicationId, "hunter2");
        await AdminExecuteAsync(
            $"UPDATE integrations.data_sources SET settings = '{{}}' WHERE application_id = '{applicationId}'");

        using var tested = await TestAsync(browser, applicationId);

        Assert.Equal(HttpStatusCode.Conflict, tested.StatusCode);
        Assert.Equal("invalid_settings", await ErrorAsync(tested));
    }

    private static Task<HttpResponseMessage> TestAsync(HttpClient browser, Guid applicationId) =>
        SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources/erp/test"), new { applicationId });

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString();

    private static Task SetKindAsync(Guid applicationId, string kind) => AdminExecuteAsync(
        $"UPDATE integrations.data_sources SET kind = '{kind}' WHERE application_id = '{applicationId}'");

    private static async Task CreateAsync(HttpClient browser, Guid applicationId, string secret,
        string key = "erp", string mode = "read_only", bool isProduction = false,
        string[]? allowedHosts = null, object? settings = null)
    {
        using var response = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/data-sources"), new
            {
                applicationId, key, name = "ERP", kind = "postgres", mode, isProduction,
                allowedHosts = allowedHosts ?? new[] { "db.internal:5432" }, secret,
                settings = settings ?? PostgresSettings(),
            });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static object Request(Guid applicationId) => new
    {
        applicationId, key = "erp", name = "ERP", kind = "postgres", mode = "read_only",
        isProduction = false, secret = "hunter2", allowedHosts = new[] { "db.internal:5432" },
        settings = PostgresSettings(),
    };

    private static object PostgresSettings(string host = "db.internal", string username = "erp_reader") =>
        new { host, port = 5432, database = "egx_genesis", username };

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

