using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #91: asynchronous Endpoints return 202 with an Execution id and status URL,
/// record the request and outcome durably, survive a worker restart, run as the caller's
/// Partner, and are readable only by that caller or a platform Admin.
/// </summary>
[Collection("Postgres")]
public sealed class ExecutionTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>, IAsyncLifetime
{
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string Entity = "LeaveRequests";
    private const string EndpointKey = "leave-request";
    private const string Model =
        """{"fields":[{"name":"days","type":"number","required":true,"min":1},{"name":"reason","type":"string"}]}""";

    private WebApplicationFactory<Program> bearerHost = null!;

    public Task InitializeAsync()
    {
        bearerHost = fixture.CreateHost().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(StubPersonalTokenScheme));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await bearerHost.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }

    private static void StubPersonalTokenScheme(IServiceCollection services) =>
        services.PostConfigure<AuthenticationOptions>(options =>
            options.SchemeMap[EndpointRouting.PersonalTokenScheme].HandlerType = typeof(TestBearerHandler));

    private sealed record Seed(ApplicationInfo Application, Uri Origin, string Slug, Guid UserId)
    {
        public string RuntimePath => $"/api/runtime/{Slug}/v1/{EndpointKey}";
        public Uri AcceptUri => new(Origin, RuntimePath);
        public Uri StatusUri(Guid id) => new(Origin, $"/api/runtime/executions/{id}");
    }

    [Fact]
    public async Task Accept_returns_202()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var body = new { days = 3, reason = "family" };

        using var accepted = await PostJsonAsync(api, seed.AcceptUri, body, "accept-key");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var payload = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync()).RootElement;
        var id = payload.GetProperty("id").GetGuid();
        var statusUrl = payload.GetProperty("statusUrl").GetString();
        Assert.Equal($"/api/runtime/executions/{id}", statusUrl);
        Assert.Equal(statusUrl, accepted.Headers.Location?.ToString());

        using var document = await AdminReaderAsync(
            "SELECT state, endpoint_key, caller_kind, caller_id, request_body FROM endpoints.executions WHERE id = $1", id);
        var row = document.RootElement;
        Assert.Equal("Accepted", row.GetProperty("state").GetString());
        Assert.Equal(EndpointKey, row.GetProperty("endpoint_key").GetString());
        Assert.Equal("user", row.GetProperty("caller_kind").GetString());
        Assert.Equal(seed.UserId.ToString(), row.GetProperty("caller_id").GetString());
        Assert.Contains("\"days\":3", row.GetProperty("request_body").GetString());

        // A replay with the same key and body returns the stored 202 and the same Execution.
        using var replay = await PostJsonAsync(api, seed.AcceptUri, body, "accept-key");
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var replayed = JsonDocument.Parse(await replay.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(id, replayed.GetProperty("id").GetGuid());
        Assert.Equal(statusUrl, replay.Headers.Location?.ToString());
        Assert.Equal(1L, await AdminScalarAsync<long>("SELECT count(*) FROM endpoints.executions"));

        // The same key with a different body is refused 422.
        using var reused = await PostJsonAsync(api, seed.AcceptUri, new { days = 4, reason = "family" }, "accept-key");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.StartsWith("application/problem+json", reused.Content.Headers.ContentType?.ToString());
        Assert.Equal("idempotency_key_reused",
            JsonDocument.Parse(await reused.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());

        using var missing = await PostJsonAsync(api, seed.AcceptUri, body, idempotencyKey: null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("missing_idempotency_key",
            JsonDocument.Parse(await missing.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        Assert.Equal(1L, await AdminScalarAsync<long>("SELECT count(*) FROM endpoints.executions"));
    }

    [Fact]
    public async Task Foreign_caller_404()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed);

        using var own = await api.GetAsync(seed.StatusUri(id));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);

        using var foreignClient = BearerClient(Guid.NewGuid());
        using var foreign = await foreignClient.GetAsync(seed.StatusUri(id));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("application/problem+json", foreign.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await foreign.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("about:blank", problem.GetProperty("type").GetString());
        Assert.Equal("Execution not found", problem.GetProperty("title").GetString());
        Assert.Equal(404, problem.GetProperty("status").GetInt32());
        Assert.Equal("execution_not_found", problem.GetProperty("code").GetString());

        using var anonymous = bearerHost.CreateClient();
        using var unauthenticated = await anonymous.GetAsync(seed.StatusUri(id));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // A cookie-authenticated platform Admin reads any Execution of the Application.
        await fixture.Realm.AllowOriginAsync(seed.Origin);
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, seed.Origin, AdminUsername, AdminPassword);
        using var adminRead = await admin.GetAsync(seed.StatusUri(id));
        Assert.Equal(HttpStatusCode.OK, adminRead.StatusCode);
    }

    [Fact]
    public async Task Accepted_survives_a_worker_restart_and_finishes_once()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed, new { days = 3, reason = "family" }, "restart-key");
        Assert.Equal("Accepted", await AdminScalarAsync<string>(
            "SELECT state FROM endpoints.executions WHERE id = $1", id));

        await using var worker = new ExecutionWorkerHarness();
        await worker.RestartAsync();
        var status = await WaitForStateAsync(api, seed, id, "Succeeded");
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM endpoints.executions WHERE id = $1", id));
        var result = status.GetProperty("result");
        Assert.Equal(201, result.GetProperty("status").GetInt32());
        var created = JsonDocument.Parse(result.GetProperty("body").GetString()!).RootElement;
        Assert.NotEqual(Guid.Empty, created.GetProperty("id").GetGuid());
        Assert.Equal(1, created.GetProperty("dataModelVersion").GetInt32());
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seed.Application.Id));

        // A completed Execution is never claimed again; replaying Accept returns the same 202.
        await worker.ReconcileAsync();
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seed.Application.Id));
        using var replay = await PostJsonAsync(api, seed.AcceptUri, new { days = 3, reason = "family" }, "restart-key");
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(id, JsonDocument.Parse(await replay.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid());
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM endpoints.executions WHERE id = $1", id));
    }

    [Fact]
    public async Task Reclaim_does_not_repeat()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed, new { days = 3, reason = "family" });

        // A host claimed the row and died before acting; after the 60s bound it is stale.
        await AdminExecuteAsync(
            "UPDATE endpoints.executions SET state = 'Claimed', started_at = now() - interval '2 minutes' WHERE id = $1",
            id);
        await using var worker = new ExecutionWorkerHarness();
        await worker.ReconcileAsync();

        var failed = await ReadStatusAsync(api, seed, id);
        Assert.Equal("Failed", failed.GetProperty("state").GetString());
        Assert.Equal("unknown_outcome", failed.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seed.Application.Id));

        await worker.ReconcileAsync();
        var still = await ReadStatusAsync(api, seed, id);
        Assert.Equal("Failed", still.GetProperty("state").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seed.Application.Id));
    }

    [Fact]
    public async Task Failure_shape()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed, new { days = 0, reason = "invalid" });

        await using var worker = new ExecutionWorkerHarness();
        await worker.ReconcileAsync();

        var failed = await ReadStatusAsync(api, seed, id);
        Assert.Equal("Failed", failed.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("result").ValueKind);
        var error = failed.GetProperty("error");
        Assert.Equal("about:blank", error.GetProperty("type").GetString());
        Assert.Equal("Endpoint call failed", error.GetProperty("title").GetString());
        Assert.Equal(422, error.GetProperty("status").GetInt32());
        Assert.Equal("body_invalid", error.GetProperty("code").GetString());
        var errorProperties = error.EnumerateObject().Select(property => property.Name).Order().ToArray();
        Assert.Equal(["code", "status", "title", "type"], errorProperties);
        var raw = failed.GetRawText();
        Assert.DoesNotContain("detail", raw);
        Assert.DoesNotContain("errors", raw);
        Assert.DoesNotContain("days", raw);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seed.Application.Id));
    }

    [Fact]
    public async Task Worker_runs_as_the_callers_partner()
    {
        var partnerId = Guid.NewGuid();
        var seed = await SeedAsyncEndpointAsync(partnerId);
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed, new { days = 3, reason = "family" });

        await using var worker = new ExecutionWorkerHarness();
        await worker.ReconcileAsync();

        var status = await ReadStatusAsync(api, seed, id);
        Assert.Equal("Succeeded", status.GetProperty("state").GetString());
        Assert.Equal(partnerId, await AdminScalarAsync<Guid>(
            "SELECT partner_owner_id FROM records.business_records WHERE application_id = $1", seed.Application.Id));
    }

    [Fact]
    public async Task Revoked_caller_execution_fails()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed, new { days = 3, reason = "family" });

        await AdminExecuteAsync(
            "DELETE FROM access.role_grants WHERE application_id = $1 AND grantee_type = 'user' AND grantee = $2",
            seed.Application.Id, seed.UserId.ToString());
        await using var worker = new ExecutionWorkerHarness();
        await worker.ReconcileAsync();

        var failed = await ReadStatusAsync(api, seed, id);
        Assert.Equal("Failed", failed.GetProperty("state").GetString());
        Assert.Equal("forbidden", failed.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(403, failed.GetProperty("error").GetProperty("status").GetInt32());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seed.Application.Id));
    }

    [Fact]
    public async Task Worker_claim_policy_needs_setting()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var applicationId = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO endpoints.executions
                (id, application_id, endpoint_key, caller_kind, caller_id, state, status_url)
            VALUES ($1, $2, 'leave-request', 'user', $3, 'Accepted', $4)
            """, Guid.NewGuid(), applicationId, Guid.NewGuid().ToString(),
            $"/api/runtime/executions/{Guid.NewGuid()}");

        await using var connection = new NpgsqlConnection(
            SharedTablesFixture.ConnectionStringFor("endpoints"));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(0L, await ScalarAsync(connection, transaction,
            "SELECT count(*) FROM endpoints.executions"));
        await ExecuteAsync(connection, transaction, "SELECT set_config('app.execution_worker', 'on', true)");
        Assert.Equal(1L, await ScalarAsync(connection, transaction,
            "SELECT count(*) FROM endpoints.executions"));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Execution_audited()
    {
        var seed = await SeedAsyncEndpointAsync();
        using var api = BearerClient(seed.UserId);
        var id = await AcceptAsync(api, seed, new { days = 3, reason = "family" });

        await using var worker = new ExecutionWorkerHarness();
        await worker.ReconcileAsync();
        Assert.Equal("Succeeded", (await ReadStatusAsync(api, seed, id)).GetProperty("state").GetString());

        var rows = await AdminRowsAsync(
            """
            SELECT event_type, actor, details::text FROM audit.audit_records
            WHERE details->>'executionId' = $1 ORDER BY seq
            """,
            reader => (Event: reader.GetString(0), Actor: reader.GetString(1), Details: reader.GetString(2)),
            id.ToString());
        Assert.Equal(["execution.accepted", "execution.finished", "execution.read"],
            rows.Select(row => row.Event).ToArray());
        Assert.All(rows, row => Assert.Equal(seed.UserId.ToString(), row.Actor));
    }

    [Fact]
    public async Task Retention_removes_old_executions()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var recent = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO endpoints.executions
                (id, application_id, endpoint_key, caller_kind, caller_id, state, status_url, created_at)
            VALUES
                (gen_random_uuid(), $1, 'leave-request', 'user', $2, 'Succeeded', '/api/runtime/executions/old-a', now() - interval '31 days'),
                (gen_random_uuid(), $3, 'leave-request', 'user', $2, 'Succeeded', '/api/runtime/executions/old-b', now() - interval '31 days'),
                ($4, $1, 'leave-request', 'user', $2, 'Succeeded', '/api/runtime/executions/recent', now())
            """, Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid(), recent);

        await using var worker = new ExecutionWorkerHarness();
        await worker.ReconcileAsync();

        Assert.Equal(1L, await AdminScalarAsync<long>("SELECT count(*) FROM endpoints.executions"));
        Assert.Equal(recent, await AdminScalarAsync<Guid>("SELECT id FROM endpoints.executions"));
    }

    private async Task<Seed> SeedAsyncEndpointAsync(Guid? partnerId = null)
    {
        await new SharedTablesFixture().ResetDataAsync();
        var adminId = await fixture.Realm.GetUserIdAsync(AdminUsername);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();

        var slug = "exec-" + Guid.NewGuid().ToString("N")[..10];
        var application = await applications.CreateAsync(slug, "Execution Test")
            ?? throw new InvalidOperationException($"Could not create Application {slug}.");
        var userId = Guid.NewGuid();

        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.DataModel,
            Entity, Model, 0);
        var endpoint = $$"""
            {"method":"POST","path":"{{EndpointKey}}","mode":"records",
             "target":{"entity":"{{Entity}}","operation":"create"},"async":true}
            """;
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Endpoint,
            EndpointKey, endpoint, 0);
        var permissions = $$"""
            {"permissions":[
              {"action":"invoke","entity":"{{EndpointKey}}"},
              {"action":"create","entity":"{{Entity}}"},
              {"action":"read","entity":"{{Entity}}"},
              {"action":"write","entity":"{{Entity}}","field":"days"},
              {"action":"write","entity":"{{Entity}}","field":"reason"}
            ]}
            """;
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.RolePermissions,
            "clerk", permissions, 0);
        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        Assert.NotNull(await applications.PublishAsync(application.Id, adminId, "test", drafts, []));

        await access.GrantMembershipAsync(application.Id, userId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(application.Id, "clerk", userId);
        if (partnerId is { } partner)
        {
            await AdminExecuteAsync(
                "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, $3)",
                partner, Guid.NewGuid().ToString("N"), "Execution Partner");
            await AdminExecuteAsync(
                "INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)",
                userId, partner);
        }
        return new Seed(application, new Uri($"https://{slug}.egx.test"), slug, userId);
    }

    private HttpClient BearerClient(Guid userId)
    {
        var client = bearerHost.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userId.ToString());
        return client;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, Uri url, object body,
        string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static async Task<Guid> AcceptAsync(HttpClient client, Seed seed,
        object? body = null, string? idempotencyKey = null)
    {
        using var response = await PostJsonAsync(client, seed.AcceptUri,
            body ?? new { days = 3, reason = "family" },
            idempotencyKey ?? "accept-" + Guid.NewGuid().ToString("N"));
        Assert.True(response.StatusCode == HttpStatusCode.Accepted,
            $"Accept failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ReadStatusAsync(HttpClient client, Seed seed, Guid id)
    {
        using var response = await client.GetAsync(seed.StatusUri(id));
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"Status read failed: {(int)response.StatusCode} {raw}");
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    private static async Task<JsonElement> WaitForStateAsync(HttpClient client, Seed seed, Guid id,
        string state)
    {
        JsonElement? last = null;
        await Eventually.WaitAsync(async () =>
        {
            using var response = await client.GetAsync(seed.StatusUri(id));
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            last = document.RootElement.Clone();
            var current = last.Value.GetProperty("state").GetString();
            if (current == "Failed")
                Assert.Fail($"Execution {id} failed while waiting for {state}: {last.Value.GetRawText()}");
            return current == state;
        }, $"Execution {id} to reach {state}");
        return last!.Value;
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private static async Task<JsonDocument> AdminReaderAsync(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < reader.FieldCount; index++)
            row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
        return JsonDocument.Parse(JsonSerializer.Serialize(row));
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlyList<T>> AdminRowsAsync<T>(string sql,
        Func<NpgsqlDataReader, T> read, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        var rows = new List<T>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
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
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
