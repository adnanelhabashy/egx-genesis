using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class DispatcherApiTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>, IAsyncLifetime
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private WebApplicationFactory<Program> bearerHost = null!;

    public Task InitializeAsync()
    {
        bearerHost = fixture.CreateHost().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(StubPersonalTokenScheme));
        return Task.CompletedTask;
    }

    // Program.cs registers the real PersonalToken scheme (#244); swap its handler for the GUID stub.
    private static void StubPersonalTokenScheme(IServiceCollection services) =>
        services.PostConfigure<AuthenticationOptions>(options =>
            options.SchemeMap[EndpointRouting.PersonalTokenScheme].HandlerType = typeof(TestBearerHandler));

    public async Task DisposeAsync()
    {
        await bearerHost.DisposeAsync();
        Npgsql.NpgsqlConnection.ClearAllPools();
    }

    [Trait("Suite", "All")]
    [Fact]
    public async Task Publish_without_restart()
    {
        var peerUrl = new Uri("http://peer.test");
        await using var peer = fixture.CreateHost(new Dictionary<string, string?> { ["Platform:HostName"] = "peer" })
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(StubPersonalTokenScheme));
        var gate = new PeerTransport(peerUrl, peer.Server.CreateHandler());
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:HostName"] = "main",
            ["Platform:Hosts"] = peerUrl.ToString(),
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(nameof(ReleaseRefreshClient)).ConfigurePrimaryHttpMessageHandler(() => gate);
            StubPersonalTokenScheme(services);
        }));

        using var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = Guid.NewGuid();
        await SaveEndpointAsync(applicationId, userId, "get-order", "orders/{id:guid}");
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "get-order");
        using var published = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "get-order");

        var id = Guid.NewGuid();
        await SeedRecordAsync(applicationId, id, "orders");
        foreach (var server in new[] { host, peer })
        {
            using var client = server.CreateClient();
            using var response = await GetWithBearerAsync(client, $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/orders/{id}", userId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // Before Release 2 the peer's cache already answers; Release 2 replaces it on both hosts.
        Assert.NotNull(peer.Services.GetRequiredService<ActiveRouteCache>().Get(applicationId, 1));
    }

    [Fact]
    public async Task OpenApi_pinned_per_release()
    {
        await ResetAsync();
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = Guid.NewGuid();
        await SaveEndpointAsync(applicationId, userId, "get-order", "orders/{id:guid}");
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "get-order");
        using var first = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(first.StatusCode == HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "get-order");

        await SaveEndpointAsync(applicationId, userId, "get-customer", "customers/{id:guid}", revision: 0);
        await SaveRolePermissionsAsync(applicationId, userId, 1, "get-order", "get-customer");
        using var second = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await GrantInvokeAsync(applicationId, userId, "get-order", "get-customer");

        using var rolledBack = await SendDesignAsync(admin, HttpMethod.Post, slug, "rollback", new { releaseNo = 1, reason = "pin check" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);

        using var client = bearerHost.CreateClient();
        using var doc = await GetWithBearerAsync(client, $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/openapi.json", userId);
        Assert.Equal(HttpStatusCode.OK, doc.StatusCode);
        Assert.Equal("application/vnd.oai.openapi+json", doc.Content.Headers.ContentType?.MediaType);
        Assert.Contains(doc.Content.Headers.ContentType!.Parameters, parameter => parameter.Name == "version" && parameter.Value == "3.1");
        var root = JsonDocument.Parse(await doc.Content.ReadAsStringAsync()).RootElement;
        Assert.StartsWith("3.1", root.GetProperty("openapi").GetString());
        Assert.Equal("1", root.GetProperty("info").GetProperty("version").GetString());
        var paths = root.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/orders/{id}", out _));
        Assert.False(paths.TryGetProperty("/customers/{id}", out _));
    }

    [Fact]
    public async Task Docs_not_public()
    {
        await ResetAsync();
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = Guid.NewGuid();
        var ungrantedId = Guid.NewGuid();
        await SaveEndpointAsync(applicationId, userId, "get-order", "orders/{id:guid}");
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "get-order");
        using var published = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "get-order");

        using var anonymous = bearerHost.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/openapi.json")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync($"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/docs")).StatusCode);

        using var ungranted = await GetWithBearerAsync(anonymous, $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/docs", ungrantedId);
        Assert.Equal(HttpStatusCode.Forbidden, ungranted.StatusCode);
        using var ungrantedDoc = await GetWithBearerAsync(anonymous, $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/openapi.json", ungrantedId);
        Assert.Equal(HttpStatusCode.Forbidden, ungrantedDoc.StatusCode);

        using var docs = await GetWithBearerAsync(anonymous, $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/docs", userId);
        Assert.Equal(HttpStatusCode.OK, docs.StatusCode);
        var html = await docs.Content.ReadAsStringAsync();
        Assert.Contains("/swagger-ui/swagger-ui.css", html);
        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"https://{BffLoginFixture.PlatformDomain}/swagger-ui/swagger-ui.css")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"https://{BffLoginFixture.PlatformDomain}/swagger-ui/runtime-docs.js")).StatusCode);
    }

    [Fact]
    public async Task Errors_are_problem_details()
    {
        await ResetAsync();
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = Guid.NewGuid();
        await SaveEndpointAsync(applicationId, userId, "get-order", "orders/{id:guid}");
        await SaveEndpointAsync(applicationId, userId, "update-order", "orders/{id:guid}", method: "PUT", operation: "update", revision: 0);
        await SaveEndpointAsync(applicationId, userId, "create-order", "orders", method: "POST", operation: "create", revision: 0);
        await SaveEndpointAsync(applicationId, userId, "start-permit", "permits", method: "POST", mode: "workflow", revision: 0);
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "get-order", "update-order", "create-order", "start-permit");
        using var published = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "get-order", "update-order", "create-order", "start-permit");

        using var client = bearerHost.CreateClient();
        var origin = $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1";
        var missingId = Guid.NewGuid();

        var noToken = await client.GetAsync($"{origin}/orders/{missingId}");
        await AssertProblemAsync(noToken, 401, "unauthorized");

        var noGrant = await GetWithBearerAsync(client, $"{origin}/orders/{missingId}", Guid.NewGuid());
        await AssertProblemAsync(noGrant, 403, "forbidden");

        var badRoute = await GetWithBearerAsync(client, $"{origin}/orders/not-a-guid", userId);
        await AssertProblemAsync(badRoute, 404, "route_not_found");

        var noRecord = await GetWithBearerAsync(client, $"{origin}/orders/{missingId}", userId);
        await AssertProblemAsync(noRecord, 404, "record_not_found");

        var wrongMethod = new HttpRequestMessage(HttpMethod.Delete, $"{origin}/orders/{missingId}");
        wrongMethod.Headers.Authorization = new("Bearer", userId.ToString());
        var methodNotAllowed = await client.SendAsync(wrongMethod);
        Assert.Equal("GET,PUT", methodNotAllowed.Content.Headers.TryGetValues("Allow", out var allow) ? string.Join(",", allow) : null);
        await AssertProblemAsync(methodNotAllowed, 405, "method_not_allowed");

        using var malformed = new HttpRequestMessage(HttpMethod.Post, $"{origin}/orders") { Content = new StringContent("{bad", Encoding.UTF8, "application/json") };
        malformed.Headers.Authorization = new("Bearer", userId.ToString());
        await AssertProblemAsync(await client.SendAsync(malformed), 400, "body_invalid");

        var created = await PostJsonWithBearerAsync(client, $"{origin}/orders", new { amount = 100 }, userId);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var recordId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        using var invalidUpdate = new HttpRequestMessage(HttpMethod.Put, $"{origin}/orders/{recordId}")
        {
            Content = JsonContent.Create(new { revision = 1, data = new { amount = "not-a-number" } }),
        };
        invalidUpdate.Headers.Authorization = new("Bearer", userId.ToString());
        await AssertProblemAsync(await client.SendAsync(invalidUpdate), 422, "body_invalid");

        using var staleUpdate = new HttpRequestMessage(HttpMethod.Put, $"{origin}/orders/{recordId}")
        {
            Content = JsonContent.Create(new { revision = 99, data = new { amount = 200 } }),
        };
        staleUpdate.Headers.Authorization = new("Bearer", userId.ToString());
        await AssertProblemAsync(await client.SendAsync(staleUpdate), 409, "stale_revision");

        var badWorkflowBody = await PostJsonWithBearerAsync(client, $"{origin}/permits", new { amount = 100 }, userId);
        await AssertProblemAsync(badWorkflowBody, 422, "body_invalid");
    }

    [Fact]
    public async Task Wrong_method_405()
    {
        await ResetAsync();
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = Guid.NewGuid();
        await SaveEndpointAsync(applicationId, userId, "get-order", "orders/{id:guid}");
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "get-order");
        using var published = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "get-order");

        using var client = bearerHost.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/orders/{Guid.NewGuid()}");
        request.Headers.Authorization = new("Bearer", userId.ToString());
        using var response = await client.SendAsync(request);
        await AssertProblemAsync(response, 405, "method_not_allowed");
        Assert.Equal("GET", string.Join(",", response.Content.Headers.GetValues("Allow")));
    }

    [Fact]
    public async Task List_endpoint_returns_every_record_across_pages()
    {
        await ResetAsync();
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = Guid.NewGuid();
        await SaveEndpointAsync(applicationId, userId, "list-orders", "orders", operation: "list");
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "list-orders");
        using var published = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "list-orders");
        await SeedRecordsAsync(applicationId, "orders", 101);

        using var client = bearerHost.CreateClient();
        using var response = await GetWithBearerAsync(client,
            $"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/orders", userId);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var rows = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.EnumerateArray().ToArray();
        Assert.Equal(101, rows.Length);
        Assert.Equal(101, rows.Select(row => row.GetProperty("id").GetGuid()).Distinct().Count());
        Assert.All(rows, row => Assert.Equal(1, row.GetProperty("revision").GetInt32()));
    }

    [Fact]
    public async Task Dispatcher_ignores_session_cookie()
    {
        await ResetAsync();
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var (slug, applicationId) = await CreateAppAsync(admin);
        var userId = await SubOfAsync("amira.hassan");
        await SaveEndpointAsync(applicationId, userId, "get-order", "orders/{id:guid}");
        await SaveOrdersModelAsync(applicationId, userId);
        await SaveRolePermissionsAsync(applicationId, userId, 0, "get-order");
        using var published = await SendDesignAsync(admin, HttpMethod.Post, slug, "publish");
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        await GrantInvokeAsync(applicationId, userId, "get-order");

        using var browser = fixture.CreateBrowser(fixture.CreateHost());
        using var host = fixture.CreateHost();
        await LoginAsync(browser, new Uri($"https://{slug}.egx.test"), "amira.hassan", "amira-dev-only");
        using var cookieOnly = await browser.GetAsync($"https://{BffLoginFixture.PlatformDomain}/api/runtime/{slug}/v1/orders/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.Unauthorized, cookieOnly.StatusCode);
    }

    [Fact]
    public async Task Cookie_runtime_route_still_needs_csrf()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, BffLoginFixture.HrOrigin, "amira.hassan", "amira-dev-only");
        using var response = await browser.PostAsJsonAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/runtime/entry-points/x/start"),
            new { startId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("csrf_required", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    private async Task ResetAsync() => await new SharedTablesFixture().ResetDataAsync();

    private static async Task<(string Slug, Guid Id)> CreateAppAsync(HttpClient admin)
    {
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendDesignAsync(admin, HttpMethod.Post, "", "", new { slug, name = "Dispatcher Test" }, "/api/admin/applications");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (slug, await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug));
    }

    private async Task GrantInvokeAsync(Guid applicationId, Guid userId, params string[] endpointKeys)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, userId, creator: false, reviewer: false);
        await access.DefineRoleAsync(applicationId, "caller");
        await access.GrantRoleToUserAsync(applicationId, "caller", userId);
        foreach (var key in endpointKeys)
            await access.GrantPermissionAsync(applicationId, "caller", "invoke", key);
        await access.GrantPermissionAsync(applicationId, "caller", "read", "orders");
        await access.GrantPermissionAsync(applicationId, "caller", "create", "orders");
        await access.GrantPermissionAsync(applicationId, "caller", "update", "orders");
        await access.GrantPermissionAsync(applicationId, "caller", "write", "orders", "amount");
    }

    private async Task SaveOrdersModelAsync(Guid applicationId, Guid actorId) =>
        await fixture.Factory.Services.GetRequiredService<IApplications>().SaveDraftAsync(applicationId, actorId,
            DefinitionKind.DataModel, "orders", """{"fields":[{"name":"amount","type":"number","required":true}]}""", 0);

    private async Task SaveRolePermissionsAsync(Guid applicationId, Guid actorId, int revision, params string[] endpointKeys)
    {
        var permissions = endpointKeys.Select(key => (object)new { action = "invoke", entity = key })
            .Concat([(object)new { action = "read", entity = "orders" }, (object)new { action = "create", entity = "orders" },
                (object)new { action = "update", entity = "orders" }, (object)new { action = "write", entity = "orders", field = "amount" }])
            .ToArray();
        await fixture.Factory.Services.GetRequiredService<IApplications>().SaveDraftAsync(applicationId, actorId,
            DefinitionKind.RolePermissions, "caller", JsonSerializer.Serialize(new { permissions }), revision);
    }

    private async Task SaveEndpointAsync(Guid applicationId, Guid actorId, string key, string path,
        string method = "GET", string mode = "records", string operation = "get", int revision = 0)
    {
        var target = mode == "workflow" ? "{\"workflow\":\"issue-permit\"}" : $"{{\"entity\":\"orders\",\"operation\":\"{operation}\"}}";
        var json = $$"""{"method":"{{method}}","path":"{{path}}","mode":"{{mode}}","target":{{target}},"async":false}""";
        await fixture.Factory.Services.GetRequiredService<IApplications>()
            .SaveDraftAsync(applicationId, actorId, DefinitionKind.Endpoint, key, json, revision);
    }

    private async Task SeedRecordAsync(Guid applicationId, Guid id, string entity)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            "INSERT INTO records.business_records (id, application_id, entity, data, data_model_version, revision) VALUES ($1, $2, $3, '{\"amount\":100}', 1, 1)", conn);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task SeedRecordsAsync(Guid applicationId, string entity, int count)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            """
            INSERT INTO records.business_records (id, application_id, entity, data, data_model_version, revision)
            SELECT gen_random_uuid(), $1, $2, '{"amount":100}'::jsonb, 1, 1
            FROM generate_series(1, $3)
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        cmd.Parameters.AddWithValue(count);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static Task<HttpResponseMessage> SendDesignAsync(HttpClient browser, HttpMethod method, string slug,
        string operation, object? body = null, string? pathOverride = null) =>
        SendDesignCoreAsync(browser, method, pathOverride ?? $"/api/design/applications/{slug}/{operation}", body);

    private static async Task<HttpResponseMessage> SendDesignCoreAsync(HttpClient browser, HttpMethod method, string path, object? body)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, new Uri(PlatformOrigin, path));
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static Task<HttpResponseMessage> GetWithBearerAsync(HttpClient client, string url, Guid userId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new("Bearer", userId.ToString());
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostJsonWithBearerAsync(HttpClient client, string url, object body, Guid userId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", userId.ToString());
        return client.SendAsync(request);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status, string code)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"Expected {status} {code}, got {(int)response.StatusCode}: {raw}");
        Assert.StartsWith("application/problem+json", response.Content.Headers.ContentType?.ToString());
        var root = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(status, root.GetProperty("status").GetInt32());
        Assert.Equal(code, root.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("correlationId").GetString()));
    }

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            "SELECT actor FROM audit.audit_records WHERE event_type = 'login' AND details->>'username' = $1 ORDER BY seq DESC LIMIT 1",
            username));

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed class TestBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal)
                || !Guid.TryParse(header["Bearer ".Length..].Trim(), out var userId))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([
                new Claim("sub", userId.ToString()),
                new Claim("scope", "records:read"),
                new Claim("scope", "records:write"),
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class PeerTransport(Uri peer, HttpMessageHandler server) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly HttpMessageInvoker inMemoryApi = new(server);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.Host == peer.Host ? inMemoryApi.SendAsync(request, cancellationToken) : base.SendAsync(request, cancellationToken);
    }
}
