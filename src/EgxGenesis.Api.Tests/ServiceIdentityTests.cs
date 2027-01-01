using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Api.Tests.Studio;
using EgxGenesis.Api.Tests.Workflows;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations.Activities;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.StudioHost;
using EgxGenesis.Worker;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class ServiceIdentityTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Service_identity_tables_have_rls()
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(
            """
            SELECT n.nspname || '.' || c.relname, pg_get_userbyid(c.relowner),
                   c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT count(*) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'access' AND c.relname IN ('service_identities', 'service_grants')
            ORDER BY c.relname
            """, connection);
        var rows = new List<(string Table, string Owner, bool Rls, bool Forced, long Policies)>();
        await using (var reader = await query.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2),
                    reader.GetBoolean(3), reader.GetInt64(4)));
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
        {
            Assert.Equal("egx_migrator", row.Owner);
            Assert.True(row.Rls, $"{row.Table} RLS");
            Assert.True(row.Forced, $"{row.Table} FORCE RLS");
            Assert.True(row.Policies > 0, $"{row.Table} policy");
        }

        await using var internalId = new NpgsqlCommand(
            "SELECT id, internal FROM access.service_identities WHERE key = 'platform-internal'", connection);
        await using (var reader = await internalId.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(1));
        }
        var grant = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var forbidden = new NpgsqlCommand(
                """
                INSERT INTO access.service_grants (service_id, application_id, endpoint_key)
                SELECT id, gen_random_uuid(), 'get-order' FROM access.service_identities
                WHERE key = 'platform-internal'
                """, connection);
            await forbidden.ExecuteNonQueryAsync();
        });
        Assert.Contains("internal identity cannot hold grants", grant.MessageText);
    }

    [Fact]
    public async Task User_access_token_is_not_a_service_identity()
    {
        var (applicationId, orderId, _, _) = await fixture.SeedClaimsRecordsEndpointAsync();
        await fixture.Realm.ConfigureStudioClientAsync([]);
        var token = await fixture.Realm.UserTokenAsync(KeycloakRealm.Username,
            KeycloakRealm.UserPassword, "elsa-studio", "elsa-studio-dev-only");
        using var client = fixture.Factory.CreateClient(
            new WebApplicationFactoryClientOptions { BaseAddress = PlatformOrigin });
        using var response = await GetAsync(client, token,
            $"/api/runtime/claims/v1/orders/{orderId}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // #492: another class's reset empties applications.releases but keeps applications.applications,
    // so a host that starts then caches the active Release without its Endpoints.
    [Fact]
    public async Task The_seed_works_on_a_host_that_cached_a_half_cleaned_Application()
    {
        await fixture.SeedClaimsRecordsEndpointAsync();
        await new SharedTablesFixture().ResetDataAsync();
        await fixture.Factory.Services.GetRequiredService<ActiveReleaseSync>().SyncOnceAsync(default);

        var (_, orderId, _, _) = await fixture.SeedClaimsRecordsEndpointAsync();

        // 403, not 404: the route is known, the service just holds no grant yet.
        var (client, token) = await fixture.ServiceClientAsync("svc-claims");
        using (client)
        using (var response = await GetAsync(client, token, $"/api/runtime/claims/v1/orders/{orderId}"))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Granted_only()
    {
        var (applicationId, orderId, serviceId, adminId) = await fixture.SeedClaimsRecordsEndpointAsync();
        var (client, token) = await fixture.ServiceClientAsync("svc-claims");
        using (client)
        {
            using var denied = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderId}");
            var deniedBody = await denied.Content.ReadAsStringAsync();
            Assert.True(denied.StatusCode == HttpStatusCode.Forbidden,
                $"{(int)denied.StatusCode}: {deniedBody}");
            var error = JsonDocument.Parse(deniedBody).RootElement;
            Assert.Equal("endpoint_not_granted", error.GetProperty("error").GetString());

            await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
                .GrantAsync(serviceId, applicationId, "get-order", crossPartner: false, actorId: adminId);
            using var granted = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderId}");
            Assert.True(granted.StatusCode == HttpStatusCode.OK,
                $"{(int)granted.StatusCode}: {await granted.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task Partner_bound_rejected()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn);
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync()).RootElement
            .GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/service-identities"))
        {
            Content = JsonContent.Create(new
            {
                key = "partner-made",
                name = "Partner made",
                clientId = "partner-made-" + Guid.NewGuid().ToString("N")[..8],
            }),
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        using var response = await browser.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("platform_admin_required",
            JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
                .GetProperty("error").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.service_identities WHERE key = 'partner-made'"));
    }

    [Fact]
    public async Task Service_without_cross_partner_grant_is_denied_by_rls()
    {
        var partnerA = await fixture.SeedPartnerAsync("Partner A");
        var partnerB = await fixture.SeedPartnerAsync("Partner B");
        var (applicationId, orderA, serviceId, adminId) =
            await fixture.SeedClaimsRecordsEndpointAsync(partnerA);
        var orderB = await fixture.SeedOrderAsync(applicationId, partnerB);
        await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .GrantAsync(serviceId, applicationId, "get-order", crossPartner: false, actorId: adminId);

        var (client, token) = await fixture.ServiceClientAsync("svc-claims");
        using (client)
        {
            using var own = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderA}");
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            using var foreign = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderB}");
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        var unboundClientId = "svc-unbound-" + Guid.NewGuid().ToString("N")[..8];
        var unbound = await CreateServiceIdentityAsync("unbound-" + Guid.NewGuid().ToString("N")[..8],
            unboundClientId, null);
        await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .GrantAsync(unbound, applicationId, "get-order", crossPartner: false, actorId: adminId);
        var (unboundClient, unboundToken) = await fixture.ServiceClientAsync(unboundClientId);
        using (unboundClient)
        {
            using var denied = await GetAsync(unboundClient, unboundToken,
                $"/api/runtime/claims/v1/orders/{orderA}");
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
    }

    [Fact]
    public async Task Service_cross_partner_call_audited()
    {
        var partnerA = await fixture.SeedPartnerAsync("Partner A");
        var partnerB = await fixture.SeedPartnerAsync("Partner B");
        var (applicationId, _, serviceId, adminId) =
            await fixture.SeedClaimsRecordsEndpointAsync(partnerA);
        var orderB = await fixture.SeedOrderAsync(applicationId, partnerB);
        await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .GrantAsync(serviceId, applicationId, "get-order", crossPartner: true, actorId: adminId);

        var (client, token) = await fixture.ServiceClientAsync("svc-claims");
        using (client)
        {
            using var allowed = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderB}");
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
        var crossDetails = await AdminScalarAsync<string>(
            """
            SELECT details::text FROM audit.audit_records
            WHERE event_type = 'partner.cross_access' AND actor = $1 ORDER BY seq DESC LIMIT 1
            """, serviceId.ToString());
        Assert.Equal("get-order", JsonDocument.Parse(crossDetails).RootElement
            .GetProperty("endpointKey").GetString());
        var called = await AuditDetailAsync("service.endpoint_called", serviceId.ToString());
        Assert.Equal("true", called.GetProperty("crossPartner").GetString());
        Assert.Equal(applicationId.ToString(), called.GetProperty("applicationId").GetString());
        Assert.Equal("get-order", called.GetProperty("endpointKey").GetString());
        Assert.Equal("200", called.GetProperty("statusCode").GetString());
    }

    [Theory]
    [InlineData("api", "/internal/releases/refresh")]
    [InlineData("studio", "/internal/workflows/publish")]
    [InlineData("studio", "/internal/workflows/review")]
    [InlineData("worker", "/internal/releases/refresh")]
    public async Task Old_token_rejected(string host, string path)
    {
        var reply = await CallInternalAsync(host, path, request =>
            request.Headers.TryAddWithoutValidation("X-Internal-Token", "internal-dev-only-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, reply.Status);
    }

    [Theory]
    [InlineData("api", "/internal/releases/refresh")]
    [InlineData("studio", "/internal/workflows/publish")]
    [InlineData("studio", "/internal/workflows/review")]
    [InlineData("worker", "/internal/releases/refresh")]
    public async Task Ordinary_service_identity_cannot_call_internal_routes(string host, string path)
    {
        var clientId = "svc-ordinary-" + Guid.NewGuid().ToString("N")[..8];
        await CreateServiceIdentityAsync(clientId, clientId, null);
        var secret = await fixture.Realm.ClientSecretAsync(clientId);
        var token = await fixture.Realm.ClientCredentialsTokenAsync(clientId, secret);
        var reply = await CallInternalAsync(host, path,
            request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token));
        Assert.Equal(HttpStatusCode.Forbidden, reply.Status);
        Assert.Equal("internal_route_forbidden",
            JsonDocument.Parse(reply.Body).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Worker_host_rejects_unauthenticated_refresh()
    {
        var reply = await CallInternalAsync("worker", "/internal/releases/refresh", _ => { });
        Assert.Equal(HttpStatusCode.Unauthorized, reply.Status);
        var wrong = await CallInternalAsync("worker", "/internal/releases/refresh",
            request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
    }

    [Fact]
    public async Task Audit_names_service()
    {
        var (applicationId, orderId, serviceId, adminId) = await fixture.SeedClaimsRecordsEndpointAsync();
        await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .GrantAsync(serviceId, applicationId, "get-order", crossPartner: false, actorId: adminId);
        var (client, token) = await fixture.ServiceClientAsync("svc-claims");
        using (client)
        {
            using var ok = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderId}");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        var actor = await AdminScalarAsync<string>(
            "SELECT actor FROM audit.audit_records WHERE event_type = 'service.endpoint_called' ORDER BY seq DESC LIMIT 1");
        Assert.Equal(serviceId.ToString(), actor);
        Assert.NotEqual(adminId.ToString(), actor);
        var details = await AuditDetailAsync("service.endpoint_called", serviceId.ToString());
        Assert.Equal("get-order", details.GetProperty("endpointKey").GetString());
        Assert.Equal("false", details.GetProperty("crossPartner").GetString());
    }

    [Fact]
    public async Task Revoke_effective()
    {
        var (applicationId, orderId, serviceId, adminId) = await fixture.SeedClaimsRecordsEndpointAsync();
        var identities = fixture.Factory.Services.GetRequiredService<IServiceIdentities>();
        await identities.GrantAsync(serviceId, applicationId, "get-order", crossPartner: false, actorId: adminId);
        var (client, token) = await fixture.ServiceClientAsync("svc-claims");
        using (client)
        {
            using var ok = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderId}");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            await identities.RevokeAsync(serviceId, applicationId, "get-order", adminId);
            using var denied = await GetAsync(client, token,
                $"/api/runtime/claims/v1/orders/{orderId}");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("endpoint_not_granted",
                JsonDocument.Parse(await denied.Content.ReadAsStringAsync()).RootElement
                    .GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Admin_creates_lists_grants_and_revokes_service_identity()
    {
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), "sara.adel", "sara-dev-only");
        Assert.True(login.LoggedIn);
        var key = "svc-admin-" + Guid.NewGuid().ToString("N")[..8];
        var (applicationId, _, _, _) = await fixture.SeedClaimsRecordsEndpointAsync();

        using var created = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/service-identities"),
            new { key, name = "Admin Service", clientId = key });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        var serviceId = body.GetProperty("id").GetGuid();
        Assert.False(body.GetProperty("internal").GetBoolean());
        Assert.Equal(key, body.GetProperty("clientId").GetString());

        using var list = await browser.GetAsync(new Uri(PlatformOrigin, "/api/admin/service-identities"));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains(JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement
            .GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == serviceId);

        using var granted = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/admin/service-identities/{serviceId}/grants"),
            new { applicationId, endpointKey = "get-order", crossPartner = false });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
        Assert.True(await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .IsGrantedAsync(serviceId, applicationId, "get-order"));

        using var revoked = await SendAdminAsync(browser, HttpMethod.Delete,
            new Uri(PlatformOrigin,
                $"/api/admin/service-identities/{serviceId}/grants/{applicationId}/get-order"), null);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.False(await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .IsGrantedAsync(serviceId, applicationId, "get-order"));

        var internalId = await AdminScalarAsync<Guid>(
            "SELECT id FROM access.service_identities WHERE key = 'platform-internal'");
        using var internalGrant = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/admin/service-identities/{internalId}/grants"),
            new { applicationId, endpointKey = "get-order", crossPartner = false });
        Assert.Equal(HttpStatusCode.BadRequest, internalGrant.StatusCode);
        Assert.Equal("internal_identity_not_grantable",
            JsonDocument.Parse(await internalGrant.Content.ReadAsStringAsync()).RootElement
                .GetProperty("error").GetString());
    }

    [Fact]
    public async Task Call_endpoint_activity()
    {
        var (applicationId, orderId, serviceId, adminId) = await fixture.SeedClaimsRecordsEndpointAsync();
        await fixture.Factory.Services.GetRequiredService<IServiceIdentities>()
            .GrantAsync(serviceId, applicationId, "get-order", crossPartner: false, actorId: adminId);

        await using var provider = ActivityProvider();
        var activity = new CallEndpointActivity
        {
            ServiceKey = new Input<string>("svc-claims"),
            ApplicationSlug = new Input<string>("claims"),
            Path = new Input<string>($"/orders/{orderId}"),
            Body = new Input<string>(""),
        };
        var workflow = new Workflow(activity);
        var graph = await provider.GetRequiredService<IWorkflowGraphBuilder>().BuildAsync(workflow);
        var context = await provider.GetRequiredService<IActivityTestRunner>().RunAsync(graph, activity);
        Assert.True(context.Status == ActivityStatus.Completed,
            $"{context.Status}: {string.Join("; ", context.Exception?.Message ?? "")}");

        var result = Assert.IsType<EndpointCallResult>(context.Get(activity.Result));
        Assert.Equal(200, result.StatusCode);
        Assert.Contains(orderId.ToString(), result.Body);
        Assert.Equal(200, context.Get(activity.StatusCode));
        Assert.Contains(orderId.ToString(), context.Get(activity.ResponseBody));
        Assert.Contains(typeof(CallEndpointActivity), PlatformActivitiesRegistered.Instance.Activities);
        var details = await AuditDetailAsync("service.endpoint_called", serviceId.ToString());
        Assert.Equal("get-order", details.GetProperty("endpointKey").GetString());
    }

    private ServiceProvider ActivityProvider()
    {
        string Connection(string module) => ModuleSchemaFixture.ConnectionStringFor(module);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccessModule(_ => Connection("access"));
        services.AddAuditModule(_ => Connection("audit"));
        services.AddRecordsModule(_ => Connection("records"));
        services.AddApplicationsModule(_ => Connection("applications"), _ => Connection("app"));
        services.AddWorkflowsModule(_ => Connection("workflows"), _ => Connection("app"));
        services.AddEndpointsModule(_ => Connection("app"));
        services.AddElsa(elsa => elsa.AddPlatformActivities());
        return services.BuildServiceProvider();
    }

    private async Task<Guid> CreateServiceIdentityAsync(string key, string clientId, Guid? partnerId)
    {
        await fixture.Factory.Services.GetRequiredService<IKeycloakServiceClients>().EnsureAsync(clientId);
        var identities = fixture.Factory.Services.GetRequiredService<IServiceIdentities>();
        var existing = await identities.FindByClientIdAsync(clientId);
        return existing?.Id ?? (await identities.CreateAsync(key, key, clientId, partnerId)).Id;
    }

    private async Task<InternalReply> CallInternalAsync(string host, string path,
        Action<HttpRequestMessage> configure)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { applicationId = Guid.NewGuid(), releaseNo = 1 }),
        };
        configure(request);
        if (host == "api")
        {
            using var client = fixture.Factory.CreateClient(
                new WebApplicationFactoryClientOptions { BaseAddress = PlatformOrigin });
            using var response = await client.SendAsync(request);
            return new InternalReply(response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        WebApplication app;
        if (host == "studio")
        {
            app = StudioHostFactory.Create(new StudioHostOptions(
                fixture.Realm.Authority, "elsa-studio", "elsa-studio-dev-only",
                BffLoginFixture.PlatformDomain,
                ModuleSchemaFixture.ConnectionStringFor("applications"),
                ModuleSchemaFixture.ConnectionStringFor("access"),
                ModuleSchemaFixture.ConnectionStringFor("records"),
                ModuleSchemaFixture.ConnectionStringFor("workflows"),
                "egx-api", null, "http://127.0.0.1:0"),
                ["--environment=Development"],
                services => services.AddSingleton<IWorkflowReleasePublisher>(new StubPublisher()));
        }
        else
        {
            app = WorkerHost.Build(
            [
                $"--Applications:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("applications")}",
                $"--Applications:AppConnectionString={ModuleSchemaFixture.ConnectionStringFor("app")}",
                $"--Access:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("access")}",
                $"--Records:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("records")}",
                $"--Endpoints:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("app")}",
                $"--Workflows:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("workflows")}",
                $"--Audit:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("audit")}",
                $"--Auth:Authority={fixture.Realm.Authority}",
                "--Auth:RequireHttpsMetadata=false",
                "--Platform:RuntimeAudience=egx-api",
            ], services => services.RemoveAll<IHostedService>());
        }
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var response = await client.SendAsync(request);
            return new InternalReply(response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private async Task<JsonElement> AuditDetailAsync(string eventType, string actor)
    {
        var raw = await AdminScalarAsync<string>(
            """
            SELECT details::text FROM audit.audit_records
            WHERE event_type = $1 AND actor = $2 ORDER BY seq DESC LIMIT 1
            """, eventType, actor);
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendAdminAsync(HttpClient browser, HttpMethod method,
        Uri uri, object? body)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync()).RootElement
            .GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient client, string token, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var argument in args) command.Parameters.AddWithValue(argument);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private sealed record InternalReply(HttpStatusCode Status, string Body);

    private sealed class StubPublisher : IWorkflowReleasePublisher
    {
        public Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkflowReleasePin>>([]);
    }
}
