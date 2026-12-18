using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Api.Tests.Endpoints;

/// <summary>
/// Issue #96 (ADR-0019, ADR-0042): the Partner Endpoint gateway marks its calls; the API
/// enforces per-Partner quotas split across nodes (ADR-0042), scopes every gateway call to the
/// caller's Partner (ADR-0022), refuses a token without a Partner and an unbound Service
/// Identity (ADR-0032 amendment), and logs one Warning per 429 without the token.
/// </summary>
[Collection("Postgres")]
public sealed class PartnerGatewayTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private const string GatewayHeader = "X-Egx-Partner-Gateway";

    [Fact]
    public async Task Partner_token_reaches_scoped_data_through_gateway()
    {
        var app = await SeedAppAsync();
        var partner = await fixture.SeedPartnerAsync("Partner Gateway A");
        var userId = await SeedPartnerUserAsync(app, partner);
        var token = await CreateTokenAsync(app, userId);
        var recordId = await SeedRecordAsync(app.Id, partner);

        using var client = fixture.Factory.CreateClient();
        using var response = await SendGatewayAsync(client, app.Origin,
            $"/api/runtime/{app.Slug}/v1/orders/{recordId}", token);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(recordId, document.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(100, document.RootElement.GetProperty("data").GetProperty("amount").GetInt32());
    }

    [Fact]
    public async Task Foreign_partner_404()
    {
        var app = await SeedAppAsync();
        var partnerA = await fixture.SeedPartnerAsync("Partner Gateway A");
        var partnerB = await fixture.SeedPartnerAsync("Partner Gateway B");
        var userA = await SeedPartnerUserAsync(app, partnerA);
        var userB = await SeedPartnerUserAsync(app, partnerB);
        var tokenA = await CreateTokenAsync(app, userA);
        var tokenB = await CreateTokenAsync(app, userB);
        var recordA = await SeedRecordAsync(app.Id, partnerA);
        var recordB = await SeedRecordAsync(app.Id, partnerB);

        using var client = fixture.Factory.CreateClient();
        using var own = await SendGatewayAsync(client, app.Origin,
            $"/api/runtime/{app.Slug}/v1/orders/{recordB}", tokenB);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);

        using var foreign = await SendGatewayAsync(client, app.Origin,
            $"/api/runtime/{app.Slug}/v1/orders/{recordA}", tokenB);
        var body = await foreign.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.Equal("record_not_found", document.RootElement.GetProperty("error").GetString());

        using var allowed = await SendGatewayAsync(client, app.Origin,
            $"/api/runtime/{app.Slug}/v1/orders/{recordA}", tokenA);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("service")]
    public async Task No_partner_403(string kind)
    {
        var app = await SeedAppAsync();
        var recordId = await SeedRecordAsync(app.Id, partnerOwnerId: null);
        string token;
        if (kind == "user")
        {
            var userId = Guid.NewGuid();
            await GrantCallerAsync(app.Id, userId);
            token = await CreateTokenAsync(app, userId);
        }
        else
        {
            var secret = await fixture.Realm.ClientSecretAsync(KeycloakRealm.PlatformInternalClientId);
            token = await fixture.Realm.ClientCredentialsTokenAsync(
                KeycloakRealm.PlatformInternalClientId, secret);
        }

        using var client = fixture.Factory.CreateClient();
        var path = $"/api/runtime/{app.Slug}/v1/orders/{recordId}";
        using var response = await SendGatewayAsync(client, app.Origin, path, token);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
            $"Expected 403, got {(int)response.StatusCode}: {body}");
        using (var document = JsonDocument.Parse(body))
            Assert.Equal(kind == "user" ? "partner_required" : "service_identity_forbidden",
                document.RootElement.GetProperty("error").GetString());

        // Without the partner gateway marker the same caller keeps #86's behaviour: the user
        // passes the dispatcher, and the unbound Service Identity reaches its grant check.
        using var unmarked = await SendGatewayAsync(client, app.Origin, path, token, marked: false);
        var unmarkedBody = await unmarked.Content.ReadAsStringAsync();
        if (kind == "user")
            Assert.True(unmarked.StatusCode == HttpStatusCode.OK, unmarkedBody);
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, unmarked.StatusCode);
            using var document = JsonDocument.Parse(unmarkedBody);
            Assert.Equal("endpoint_not_granted", document.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Quota_per_node()
    {
        var app = await SeedAppAsync();
        var partner = await fixture.SeedPartnerAsync("Partner Gateway Quota");
        var userId = await SeedPartnerUserAsync(app, partner);
        var token = await CreateTokenAsync(app, userId);
        var recordId = await SeedRecordAsync(app.Id, partner);

        var overrides = new Dictionary<string, string?>
        {
            ["PartnerGateway:QuotaPerWindow"] = "4",
            ["PartnerGateway:Nodes"] = "2",
            ["PartnerGateway:WindowSeconds"] = "3600",
        };
        await using var nodeA = fixture.CreateHost(overrides);
        await using var nodeB = fixture.CreateHost(overrides);

        foreach (var node in new[] { nodeA, nodeB })
        {
            using var client = node.CreateClient();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var allowed = await SendGatewayAsync(client, app.Origin,
                    $"/api/runtime/{app.Slug}/v1/orders/{recordId}", token);
                var body = await allowed.Content.ReadAsStringAsync();
                Assert.True(allowed.StatusCode == HttpStatusCode.OK, body);
            }
            using var rejected = await SendGatewayAsync(client, app.Origin,
                $"/api/runtime/{app.Slug}/v1/orders/{recordId}", token);
            var rejectedBody = await rejected.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
            Assert.Equal("3600", Assert.Single(rejected.Headers.GetValues("Retry-After")));
            using var document = JsonDocument.Parse(rejectedBody);
            Assert.Equal("rate_limited", document.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Rate_limit_rejection_is_logged_without_token()
    {
        var app = await SeedAppAsync();
        var partner = await fixture.SeedPartnerAsync("Partner Gateway Logs");
        var userId = await SeedPartnerUserAsync(app, partner);
        var token = await CreateTokenAsync(app, userId);
        var recordId = await SeedRecordAsync(app.Id, partner);
        var logs = new CapturedLogs();

        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["PartnerGateway:QuotaPerWindow"] = "1",
            ["PartnerGateway:Nodes"] = "1",
            ["PartnerGateway:WindowSeconds"] = "3600",
        }).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<ILoggerProvider>(logs)));
        using var client = host.CreateClient();
        var path = $"/api/runtime/{app.Slug}/v1/orders/{recordId}";

        using (var allowed = await SendGatewayAsync(client, app.Origin, path, token))
            Assert.True(allowed.StatusCode == HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
        using var rejected = await SendGatewayAsync(client, app.Origin, path, token);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("3600", Assert.Single(rejected.Headers.GetValues("Retry-After")));
        using (var document = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()))
            Assert.Equal("rate_limited", document.RootElement.GetProperty("error").GetString());

        var entries = logs.Snapshot();
        var entry = Assert.Single(entries,
            item => item.Category == "EgxGenesis.Api.PartnerRateLimiting");
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal($"Partner {partner} rate limited on GET {path}", entry.Message);

        var text = string.Join("\n", entries.Select(item => item.Message));
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", text, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record SeededApp(string Slug, Guid Id, Uri Origin);

    private async Task<SeededApp> SeedAppAsync()
    {
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var slug = "pg" + Guid.NewGuid().ToString("N")[..10];
        var application = await applications.CreateAsync(slug, "Partner Gateway Test")
            ?? throw new InvalidOperationException("Could not create the Partner Gateway test Application.");
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.DataModel, "orders",
            """{"fields":[{"name":"amount","type":"number","required":true}]}""", 0);
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Endpoint, "get-order",
            """{"method":"GET","path":"orders/{id:guid}","mode":"records","target":{"entity":"orders","operation":"get"},"async":false}""",
            0);
        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        if (await applications.PublishAsync(application.Id, adminId, "seed", drafts, []) is null)
            throw new InvalidOperationException("Could not publish the Partner Gateway test Release.");
        return new SeededApp(slug, application.Id,
            new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}"));
    }

    private async Task<Guid> SeedPartnerUserAsync(SeededApp app, Guid partnerId)
    {
        var userId = Guid.NewGuid();
        await AdminExecuteAsync(
            "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)", userId, partnerId);
        await GrantCallerAsync(app.Id, userId);
        return userId;
    }

    private async Task GrantCallerAsync(Guid applicationId, Guid userId)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, userId, creator: false, reviewer: false);
        await access.DefineRoleAsync(applicationId, "caller");
        await access.GrantRoleToUserAsync(applicationId, "caller", userId);
        await access.GrantPermissionAsync(applicationId, "caller", "invoke", "get-order");
        await access.GrantPermissionAsync(applicationId, "caller", "read", "orders");
        await access.GrantPermissionAsync(applicationId, "caller", "read", "orders", "amount");
    }

    private async Task<string> CreateTokenAsync(SeededApp app, Guid userId)
    {
        var tokens = fixture.Factory.Services.GetRequiredService<IPersonalTokens>();
        var created = await tokens.CreateAsync(app.Id, userId, "gateway", ["endpoints:invoke"],
            TimeSpan.FromDays(7), "roles-hash");
        // Synthetic user ids in these gateway tests do not exist in Keycloak; seed the status cache.
        await fixture.Factory.Services.GetRequiredService<IUserStatusCache>()
            .SetAsync(userId, enabled: true, "roles-hash", DateTimeOffset.UtcNow);
        return created.Token;
    }

    private static async Task<Guid> SeedRecordAsync(Guid applicationId, Guid? partnerOwnerId)
    {
        var id = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, data_model_version, revision, partner_owner_id)
            VALUES ($1, $2, 'orders', '{"amount":100}'::jsonb, 1, 1, $3)
            """, id, applicationId, (object?)partnerOwnerId ?? DBNull.Value);
        return id;
    }

    private static Task<HttpResponseMessage> SendGatewayAsync(HttpClient client, Uri origin, string path,
        string token, bool marked = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        request.Headers.Authorization = new("Bearer", token);
        if (marked) request.Headers.Add(GatewayHeader, "1");
        return client.SendAsync(request);
    }

    private static async Task AdminExecuteAsync(string sql, params object?[] parameters)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record CapturedEntry(string Category, LogLevel Level, string Message);

    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedEntry> entries = new();

        public IReadOnlyList<CapturedEntry> Snapshot() => entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, entries);

        public void Dispose() { }

        private sealed class Capture(string category, ConcurrentQueue<CapturedEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new CapturedEntry(category, logLevel, formatter(state, exception)));
        }
    }
}
