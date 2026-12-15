using System.Security.Claims;
using System.Text;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class IdempotencyTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>, IDisposable
{
    private static readonly Guid AppA = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid AppB = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid UserV = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid PartnerA = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private const string Entity = "disclosures";
    private const string CreateKey = "create-disclosure";
    private const string UpdateKey = "update-disclosure";
    private const string Model =
        """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string"}]}""";
    private const string CreateDefinition =
        """{"method":"POST","path":"disclosures","mode":"records","target":{"entity":"disclosures","operation":"create"},"async":false,"idempotent":true}""";
    private const string UpdateDefinition =
        """{"method":"PUT","path":"disclosures/{id:guid}","mode":"records","target":{"entity":"disclosures","operation":"update"},"async":false,"idempotent":true}""";

    private readonly ServiceProvider services = EndpointsServices.Guard();

    public void Dispose() => services.Dispose();

    [Fact]
    public void Jcs_fingerprint_ignores_member_order()
    {
        var first = IdempotencyFingerprint.Compute("""{"b":2,"a":{"y":true,"x":[1,2]}}""");
        var second = IdempotencyFingerprint.Compute("""{ "a" : { "x" : [ 1, 2 ], "y" : true }, "b" : 2 }""");
        Assert.Equal(first, second);
        Assert.Equal("""{"a":{"x":[1,2],"y":true},"b":2}""",
            Jcs.Canonicalize("""{"b":2,"a":{"y":true,"x":[1,2]}}"""));

        var routeA = IdempotencyFingerprint.Compute("{}",
            new Dictionary<string, string> { ["id"] = "a", ["step"] = "b" });
        var routeB = IdempotencyFingerprint.Compute("{}",
            new Dictionary<string, string> { ["step"] = "b", ["id"] = "a" });
        var routeC = IdempotencyFingerprint.Compute("{}",
            new Dictionary<string, string> { ["id"] = "c", ["step"] = "b" });
        Assert.Equal(routeA, routeB);
        Assert.NotEqual(routeA, routeC);
    }

    [Fact]
    public void Exponent_number_rejected_before_hash()
    {
        Assert.Throws<JsonException>(() => IdempotencyFingerprint.Compute("""{"n":1e3}"""));
        Assert.Throws<JsonException>(() => Jcs.Canonicalize("""{"n":1E-2}"""));
    }

    [Fact]
    public void Oversize_body_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            IdempotencyFingerprint.Compute(new string('a', IdempotencyFingerprint.MaxBodyBytes + 1)));
    }

    [Fact]
    public async Task Replay_is_byte_identical_and_acts_once()
    {
        await db.ResetDataAsync();
        var request = new IdempotencyRequest(AppA, "user", UserU.ToString(), "disclosures/approve",
            "7JxQ2m", """{"revision":1,"outcome":"approved"}""");
        var first = await ClaimAndCompleteAsync(services, request);
        var second = await ClaimAndCompleteAsync(services, request);
        Assert.Equal("""{"number":1}""", first.Body);
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(IdempotencyOutcome.Replayed, second.Outcome);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE application_id = '{AppA}'"));

        var seeded = await SeedAsync();
        var table = Table(CreateKey, CreateDefinition);
        var body = """{"amount":100,"reason":"ok"}""";
        var httpFirst = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-http", body);
        var httpSecond = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-http", body);
        Assert.Equal(201, httpFirst.Status);
        Assert.Equal(httpFirst.Body, httpSecond.Body);
        Assert.Equal(httpFirst.ContentType, httpSecond.ContentType);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE application_id = '{AppA}'"));
    }

    [Fact]
    public async Task Missing_header_is_400()
    {
        var seeded = await SeedAsync();
        var result = await DispatchAsync(seeded, Table(CreateKey, CreateDefinition), HttpMethod.Post,
            "disclosures", UserU, null, """{"amount":100,"reason":"ok"}""");
        AssertProblem(result, 400, "missing_idempotency_key");
        Assert.Equal(0L, await CountAsync("records.business_records"));
        Assert.Equal(0L, await CountAsync("endpoints.idempotency"));
    }

    [Fact]
    public async Task Overlong_key_is_400()
    {
        var seeded = await SeedAsync();
        var result = await DispatchAsync(seeded, Table(CreateKey, CreateDefinition), HttpMethod.Post,
            "disclosures", UserU, new string('a', 129), """{"amount":100,"reason":"ok"}""");
        AssertProblem(result, 400, "invalid_idempotency_key");
        Assert.Equal(0L, await CountAsync("records.business_records"));
        Assert.Equal(0L, await CountAsync("endpoints.idempotency"));
    }

    [Fact]
    public async Task Another_callers_key_is_not_replayed()
    {
        var seeded = await SeedAsync(withUserV: true);
        var table = Table(CreateKey, CreateDefinition);
        var first = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "shared-key",
            """{"amount":100,"reason":"mine"}""");
        Assert.Equal(201, first.Status);
        var second = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserV, "shared-key",
            """{"amount":200,"reason":"theirs"}""");
        Assert.Equal(201, second.Status);
        Assert.NotEqual(first.Body, second.Body);
        Assert.Equal(2L, await CountAsync("records.business_records"));
        Assert.Equal(2L, await CountAsync("endpoints.idempotency"));
    }

    [Fact]
    public async Task Different_payload_is_422_without_details()
    {
        var seeded = await SeedAsync();
        var table = Table(CreateKey, CreateDefinition);
        var first = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-diff",
            """{"amount":100,"reason":"first"}""");
        Assert.Equal(201, first.Status);
        var firstId = JsonDocument.Parse(first.Body).RootElement.GetProperty("id").GetGuid();
        var second = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-diff",
            """{"amount":200,"reason":"second"}""");
        AssertProblem(second, 422, "idempotency_key_reused");
        using var document = JsonDocument.Parse(second.Body);
        Assert.False(document.RootElement.TryGetProperty("errors", out _));
        Assert.DoesNotContain(firstId.ToString(), second.Body);
        Assert.DoesNotContain("amount", second.Body);
        Assert.Equal(1L, await CountAsync("records.business_records"));
    }

    [Fact]
    public async Task Stale_revision_is_409()
    {
        var seeded = await SeedAsync();
        var recordId = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $"INSERT INTO records.business_records (id, application_id, entity, data_model_version, data, revision) " +
            $"VALUES ('{recordId}', '{AppA}', '{Entity}', 1, '{{\"amount\":100,\"reason\":\"ok\"}}'::jsonb, 1)");
        var table = Table(UpdateKey, UpdateDefinition);
        var stale = await DispatchAsync(seeded, table, HttpMethod.Put, $"{Entity}/{recordId}", UserU, "k-stale",
            """{"revision":99,"data":{"amount":200}}""");
        AssertProblem(stale, 409, "stale_revision");
        Assert.NotEqual("request_in_progress", JsonDocument.Parse(stale.Body).RootElement.GetProperty("code").GetString());
        Assert.Equal(0L, await CountAsync("endpoints.idempotency"));

        var retry = await DispatchAsync(seeded, table, HttpMethod.Put, $"{Entity}/{recordId}", UserU, "k-stale",
            """{"revision":1,"data":{"amount":200}}""");
        Assert.Equal(200, retry.Status);
        Assert.Equal(2, JsonDocument.Parse(retry.Body).RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(1L, await CountAsync("endpoints.idempotency"));
    }

    [Fact]
    public async Task Concurrent_duplicate_is_409_request_in_progress()
    {
        var seeded = await SeedAsync();
        var request = new IdempotencyRequest(AppA, "user", UserU.ToString(), CreateKey, "k-busy",
            """{"amount":100,"reason":"ok"}""");
        var idempotency = seeded.GetRequiredService<IEndpointIdempotency>();
        await using var held = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("app"), "egx_endpoints", AppA, UserU, PartnerScope.Internal);
        Assert.Equal(IdempotencyOutcome.Claimed, (await idempotency.ClaimAsync(held, request)).Outcome);

        var result = await DispatchAsync(seeded, Table(CreateKey, CreateDefinition), HttpMethod.Post,
            "disclosures", UserU, "k-busy", """{"amount":100,"reason":"ok"}""");
        AssertProblem(result, 409, "request_in_progress");
        Assert.NotEqual("stale_revision", JsonDocument.Parse(result.Body).RootElement.GetProperty("code").GetString());
        await held.Transaction.RollbackAsync();
        Assert.Equal(0L, await CountAsync("records.business_records"));
    }

    [Fact]
    public async Task Replay_after_role_revoke_is_403()
    {
        var seeded = await SeedAsync();
        var table = Table(CreateKey, CreateDefinition);
        var body = """{"amount":100,"reason":"ok"}""";
        var first = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-role", body);
        Assert.Equal(201, first.Status);
        await db.AdminExecuteAsync(
            $"DELETE FROM access.role_grants WHERE application_id = '{AppA}' AND role_name = 'caller' " +
            $"AND grantee_type = 'user' AND grantee = '{UserU}'");
        var replay = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-role", body);
        AssertProblem(replay, 403, "forbidden");
        Assert.DoesNotContain(first.Body, replay.Body);
        Assert.Equal(1L, await CountAsync("records.business_records"));
    }

    [Fact]
    public async Task Replay_after_partner_removal_is_denied()
    {
        var seeded = await SeedAsync(partnerForU: true);
        var table = Table(CreateKey, CreateDefinition);
        var body = """{"amount":100,"reason":"ok"}""";
        var first = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-partner", body);
        Assert.Equal(201, first.Status);
        Assert.Equal(PartnerA, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT partner_owner_id FROM records.business_records WHERE application_id = '{AppA}'"));
        await db.AdminExecuteAsync($"DELETE FROM access.partner_users WHERE user_id = '{UserU}'");
        var replay = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-partner", body);
        AssertProblem(replay, 403, "forbidden");
        Assert.DoesNotContain(first.Body, replay.Body);
        Assert.Equal(1L, await CountAsync("records.business_records"));
    }

    [Fact]
    public async Task Client_4xx_deletes_key_row_and_retry_allowed()
    {
        var seeded = await SeedAsync();
        var table = Table(CreateKey, CreateDefinition);
        var invalid = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-retry",
            """{"amount":"not-a-number","reason":"ok"}""");
        AssertProblem(invalid, 422, "body_invalid");
        Assert.Equal(0L, await CountAsync("endpoints.idempotency"));
        Assert.Equal(0L, await CountAsync("records.business_records"));

        var retry = await DispatchAsync(seeded, table, HttpMethod.Post, "disclosures", UserU, "k-retry",
            """{"amount":100,"reason":"ok"}""");
        Assert.Equal(201, retry.Status);
        Assert.Equal(1L, await CountAsync("endpoints.idempotency"));
        Assert.Equal(1L, await CountAsync("records.business_records"));
    }

    [Fact]
    public async Task Failure_rolls_back_key_row()
    {
        var seeded = await SeedAsync();
        var throwing = new EndpointDispatcher(
            seeded.GetRequiredService<IAccess>(),
            seeded.GetRequiredService<IPartnerScope>(),
            seeded.GetRequiredService<IEndpointIdempotency>(),
            new SideEffectThenThrowTarget(),
            () => SharedTablesFixture.ConnectionStringFor("app"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchAsync(throwing, seeded,
            Table(CreateKey, CreateDefinition), HttpMethod.Post, "disclosures", UserU, "k-fail",
            """{"amount":100,"reason":"ok"}"""));
        Assert.Equal(0L, await CountAsync("endpoints.idempotency"));
        Assert.Equal(0L, await CountAsync("records.business_records"));

        var retry = await DispatchAsync(seeded, Table(CreateKey, CreateDefinition), HttpMethod.Post,
            "disclosures", UserU, "k-fail", """{"amount":100,"reason":"ok"}""");
        Assert.Equal(201, retry.Status);
        Assert.Equal(1L, await CountAsync("endpoints.idempotency"));
    }

    [Fact]
    public async Task Retention_removes_old_rows()
    {
        await db.ResetDataAsync();
        await db.AdminExecuteAsync(
            $"INSERT INTO endpoints.idempotency " +
            $"(application_id, caller_kind, caller_id, endpoint_key, idempotency_key, payload_hash, created_at) " +
            $"SELECT CASE WHEN g % 2 = 0 THEN '{AppA}'::uuid ELSE '{AppB}'::uuid END, 'user', 'u', 'ep', 'old-' || g, " +
            $"decode('00', 'hex'), now() - interval '31 days' FROM generate_series(1, 1001) g;" +
            $"INSERT INTO endpoints.idempotency " +
            $"(application_id, caller_kind, caller_id, endpoint_key, idempotency_key, payload_hash, created_at) " +
            $"VALUES ('{AppA}', 'user', 'u', 'ep', 'recent', decode('00', 'hex'), now())");

        var retention = new IdempotencyRetention(SharedTablesFixture.ConnectionStringFor("retention"));
        var deleted = await retention.DeleteExpiredAsync();

        Assert.Equal(1001, deleted);
        Assert.Equal(1L, await CountAsync("endpoints.idempotency"));
        Assert.Equal("recent", await db.AdminQuerySingleAsync<string>(
            "SELECT idempotency_key FROM endpoints.idempotency"));
    }

    private async Task<ServiceProvider> SeedAsync(bool withUserV = false, bool partnerForU = false)
    {
        await db.ResetDataAsync();
        await db.AdminExecuteAsync(
            $"INSERT INTO applications.applications (id, slug, name, api_major, active_release) " +
            $"VALUES ('{AppA}', 'idem-a', 'Idempotency A', 1, NULL) " +
            $"ON CONFLICT (id) DO UPDATE SET slug = EXCLUDED.slug, name = EXCLUDED.name, active_release = NULL");

        var applications = services.GetRequiredService<IApplications>();
        await applications.SaveDraftAsync(AppA, UserU, DefinitionKind.DataModel, Entity, Model, 0);
        await applications.SaveDraftAsync(AppA, UserU, DefinitionKind.Endpoint, CreateKey, CreateDefinition, 0);
        await applications.SaveDraftAsync(AppA, UserU, DefinitionKind.Endpoint, UpdateKey, UpdateDefinition, 0);
        var drafts = await applications.GetChangedDraftsAsync(AppA);
        Assert.NotNull(await applications.PublishAsync(AppA, UserU, "test", drafts, []));

        var access = services.GetRequiredService<IAccess>();
        await GrantCallerAsync(access, UserU);
        if (withUserV)
            await GrantCallerAsync(access, UserV);
        if (partnerForU)
        {
            await db.AdminExecuteAsync(
                $"INSERT INTO access.partners (id, key, name) VALUES ('{PartnerA}', 'partner-a', 'Partner A') " +
                $"ON CONFLICT (id) DO NOTHING");
            await db.AdminExecuteAsync(
                $"INSERT INTO access.partner_users (user_id, partner_id) VALUES ('{UserU}', '{PartnerA}') " +
                $"ON CONFLICT (user_id) DO UPDATE SET partner_id = EXCLUDED.partner_id");
        }
        return services;
    }

    private static async Task GrantCallerAsync(IAccess access, Guid userId)
    {
        await access.GrantMembershipAsync(AppA, userId, creator: false, reviewer: false);
        await access.DefineRoleAsync(AppA, "caller");
        await access.GrantRoleToUserAsync(AppA, "caller", userId);
        await access.GrantPermissionAsync(AppA, "caller", "invoke", CreateKey);
        await access.GrantPermissionAsync(AppA, "caller", "invoke", UpdateKey);
        await access.GrantPermissionAsync(AppA, "caller", "create", Entity);
        await access.GrantPermissionAsync(AppA, "caller", "update", Entity);
        await access.GrantPermissionAsync(AppA, "caller", "read", Entity);
        await access.GrantPermissionAsync(AppA, "caller", "write", Entity, "amount");
        await access.GrantPermissionAsync(AppA, "caller", "write", Entity, "reason");
    }

    private static RouteTable Table(string key, string definitionJson) =>
        RouteTable.Build(AppA,
            [EndpointDefinition.Parse(key, JsonDocument.Parse(definitionJson).RootElement)]);

    private static Task<DispatchResult> DispatchAsync(IServiceProvider services, RouteTable table,
        HttpMethod method, string concretePath, Guid userId, string? idempotencyKey, string? bodyJson) =>
        DispatchAsync(services.GetRequiredService<IEndpointDispatcher>(), services, table, method,
            concretePath, userId, idempotencyKey, bodyJson);

    private static async Task<DispatchResult> DispatchAsync(IEndpointDispatcher dispatcher,
        IServiceProvider services, RouteTable table, HttpMethod method, string concretePath, Guid userId,
        string? idempotencyKey, string? bodyJson)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            TraceIdentifier = "idempotency-test",
        };
        context.Request.Method = method.Method;
        context.Request.Path = new PathString("/" + concretePath.TrimStart('/'));
        context.Request.RouteValues["path"] = concretePath.TrimStart('/');
        context.Request.ContentLength = 0;
        if (bodyJson is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(bodyJson);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(bytes);
        }
        if (idempotencyKey is not null)
            context.Request.Headers["Idempotency-Key"] = idempotencyKey;
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString())], "Test"));

        var result = await dispatcher.DispatchAsync(context, table, CancellationToken.None);
        var output = new DefaultHttpContext { RequestServices = services };
        using var stream = new MemoryStream();
        output.Response.Body = stream;
        await result.ExecuteAsync(output);
        return new DispatchResult(output.Response.StatusCode, Encoding.UTF8.GetString(stream.ToArray()),
            output.Response.ContentType);
    }

    private static void AssertProblem(DispatchResult result, int status, string code)
    {
        Assert.True(result.Status == status, $"Expected {status} {code}, got {result.Status}: {result.Body}");
        Assert.StartsWith("application/problem+json", result.ContentType);
        using var document = JsonDocument.Parse(result.Body);
        var root = document.RootElement;
        Assert.Equal(status, root.GetProperty("status").GetInt32());
        Assert.Equal(code, root.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("correlationId").GetString()));
    }

    private static async Task<IdempotencyClaim> ClaimAndCompleteAsync(IServiceProvider services,
        IdempotencyRequest request)
    {
        var idempotency = services.GetRequiredService<IEndpointIdempotency>();
        await using var transaction = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("app"), "egx_endpoints", request.ApplicationId,
            Guid.Parse(request.CallerId), PartnerScope.Internal);
        var claim = await idempotency.ClaimAsync(transaction, request);
        if (claim.Outcome != IdempotencyOutcome.Claimed)
            return claim;

        transaction.SetRole("egx_records");
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO records.business_records (id, application_id, entity, data_model_version, data, revision) " +
            "VALUES ($1, $2, 'disclosures', 1, '{}'::jsonb, 1)", transaction.Connection, transaction.Transaction))
        {
            insert.Parameters.AddWithValue(Guid.NewGuid());
            insert.Parameters.AddWithValue(request.ApplicationId);
            await insert.ExecuteNonQueryAsync();
        }
        await idempotency.CompleteAsync(transaction, request, 202, """{"number":1}""", "application/json");
        await transaction.Transaction.CommitAsync();
        return new IdempotencyClaim(IdempotencyOutcome.Claimed, 202, """{"number":1}""", "application/json");
    }

    private async Task<long> CountAsync(string table) =>
        await db.AdminQuerySingleAsync<long>($"SELECT count(*) FROM {table}");

    private sealed record DispatchResult(int Status, string Body, string? ContentType);

    private sealed class SideEffectThenThrowTarget : IEndpointTargets
    {
        public async Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
            JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct)
        {
            transaction.SetRole("egx_records");
            await using (var insert = new NpgsqlCommand(
                "INSERT INTO records.business_records (id, application_id, entity, data_model_version, data, revision) " +
                "VALUES ($1, $2, 'disclosures', 1, '{}'::jsonb, 1)", transaction.Connection, transaction.Transaction))
            {
                insert.Parameters.AddWithValue(Guid.NewGuid());
                insert.Parameters.AddWithValue(route.ApplicationId);
                await insert.ExecuteNonQueryAsync(ct);
            }
            throw new InvalidOperationException("boom");
        }
    }
}

internal static class EndpointsServices
{
    public static ServiceProvider Guard()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(
            _ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddWorkflowsModule(
            _ => SharedTablesFixture.ConnectionStringFor("workflows"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddEndpointsModule(_ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }
}
