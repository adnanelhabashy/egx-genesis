using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #483: a Personal API Token is limited to its stored scopes. Reading Endpoints
/// (records get/query/list) need records:read; everything else needs records:write; scopes
/// only narrow the existing grant, role, field and Partner checks.
/// </summary>
[Collection("Postgres")]
public sealed class TokenScopeTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private const string RolesHash = "roles-hash";
    private const string ModelJson =
        """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"}]}""";
    private const string FormJson =
        """
        {"title":"Disclosure Step","name":"DisclosureStep","entity":"disclosures","components":[
          {"type":"number","key":"amount","label":"Amount"},
          {"type":"textfield","key":"note","label":"Note"},
          {"type":"button","key":"submit","action":"submit","label":"Submit"}
        ]}
        """;

    private static readonly string[] EndpointKeys =
    [
        "workflow-start", "start-disclosure.start", "step-accept",
        "records-get", "records-query", "records-list", "records-create", "records-update",
        "records-get-create", "async-records-create",
    ];

    [Fact]
    public async Task Every_mode_and_operation_enforces_the_needed_scope()
    {
        var seeded = await SeedAppAsync();
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["read"] = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:read"),
            ["write"] = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:write"),
            ["both"] = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId,
                "records:read", "records:write"),
            // An existing token stored with the old name grants nothing (#483).
            ["unknown"] = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "endpoints:invoke"),
        };

        var kinds = new[]
        {
            new Kind("workflow", "records:write", HttpMethod.Post, "/workflow-start",
                () => new { startId = Guid.NewGuid() }, 202, NeedsRecord: false, NeedsTask: false),
            new Kind("start", "records:write", HttpMethod.Post, "/disclosures/start",
                () => new { startId = Guid.NewGuid(), data = new { amount = 5, note = "start" } }, 202,
                NeedsRecord: false, NeedsTask: false),
            new Kind("step", "records:write", HttpMethod.Post, "/disclosures/{recordId}/review/accept",
                () => new { revision = 1, outcome = "Accept", data = new { amount = 9, note = "done" } }, 200,
                NeedsRecord: true, NeedsTask: true),
            new Kind("records.get", "records:read", HttpMethod.Get, "/records/{recordId}", null, 200,
                NeedsRecord: false, NeedsTask: false),
            new Kind("records.query", "records:read", HttpMethod.Get, "/records/query", null, 200,
                NeedsRecord: false, NeedsTask: false),
            new Kind("records.list", "records:read", HttpMethod.Get, "/records/list", null, 200,
                NeedsRecord: false, NeedsTask: false),
            new Kind("records.create", "records:write", HttpMethod.Post, "/records",
                () => new { amount = 10, note = "created" }, 201, NeedsRecord: false, NeedsTask: false),
            new Kind("records.update", "records:write", HttpMethod.Put, "/records/{recordId}",
                () => new { revision = 1, data = new { amount = 11, note = "updated" } }, 200,
                NeedsRecord: true, NeedsTask: false),
        };

        using var client = fixture.Factory.CreateClient();
        foreach (var kind in kinds)
        {
            foreach (var (variant, token) in tokens)
            {
                var recordId = kind.NeedsRecord || kind.NeedsTask ? await SeedRecordAsync(seeded) : seeded.RecordId;
                var taskId = kind.NeedsTask ? await SeedTaskAsync(seeded, recordId) : Guid.Empty;
                var path = kind.Path.Replace("{recordId}", recordId.ToString());
                var idempotencyKey = kind.Name is "start" or "step"
                    ? $"scope-{kind.Name}-{variant}-{Guid.NewGuid():N}"
                    : null;

                var before = await SnapshotAsync(seeded, taskId, recordId);
                using var request = new HttpRequestMessage(kind.Method,
                    new Uri(seeded.Origin, $"/api/runtime/{seeded.Slug}/v1{path}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (kind.Body is not null) request.Content = JsonContent.Create(kind.Body());
                if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
                using var response = await client.SendAsync(request);
                var raw = await response.Content.ReadAsStringAsync();

                var allowed = variant == "both"
                    || (variant == "read" && kind.Needed == "records:read")
                    || (variant == "write" && kind.Needed == "records:write");
                if (allowed)
                {
                    Assert.True((int)response.StatusCode == kind.SuccessStatus,
                        $"{kind.Name} with {variant}: expected {kind.SuccessStatus}, got {(int)response.StatusCode} {raw}");
                    continue;
                }

                Assert.True((int)response.StatusCode == 403,
                    $"{kind.Name} with {variant}: expected 403, got {(int)response.StatusCode} {raw}");
                Assert.StartsWith("application/problem+json", response.Content.Headers.ContentType?.ToString());
                var problem = JsonDocument.Parse(raw).RootElement;
                Assert.Equal("insufficient_scope", problem.GetProperty("code").GetString());
                Assert.Contains(kind.Needed, problem.GetProperty("detail").GetString());
                Assert.Equal($"Bearer error=\"insufficient_scope\", scope=\"{kind.Needed}\"",
                    string.Join(",", response.Headers.WwwAuthenticate.Select(value => value.ToString())));

                var after = await SnapshotAsync(seeded, taskId, recordId);
                Assert.Equal(before.Starts, after.Starts);
                Assert.Equal(before.Records, after.Records);
                Assert.Equal(before.Executions, after.Executions);
                Assert.Equal(before.Idempotency, after.Idempotency);
                if (kind.NeedsTask) Assert.Equal("Pending:1", after.TaskState);
                if (kind.Name == "records.update") Assert.Equal(1, after.RecordRevision);
            }
        }
    }

    [Fact]
    public async Task Get_endpoint_targeting_create_needs_records_write_not_the_http_method()
    {
        var seeded = await SeedAppAsync();
        var readToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:read");
        var writeToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:write");
        using var client = fixture.Factory.CreateClient();
        var before = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);

        using (var denied = await SendAsync(client, seeded, HttpMethod.Get, "/get-create", readToken))
        {
            var raw = await denied.Content.ReadAsStringAsync();
            Assert.True(denied.StatusCode == HttpStatusCode.Forbidden,
                $"GET create with read-only token: {(int)denied.StatusCode} {raw}");
            var problem = JsonDocument.Parse(raw).RootElement;
            Assert.Equal("insufficient_scope", problem.GetProperty("code").GetString());
            Assert.Contains("records:write", problem.GetProperty("detail").GetString());
            Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"records:write\"",
                string.Join(",", denied.Headers.WwwAuthenticate.Select(value => value.ToString())));
        }
        var afterDenied = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        Assert.Equal(before.Records, afterDenied.Records);

        // A write token passes the scope check; a GET request carries no body, so Records
        // refuses it as body_invalid instead of insufficient_scope, and still writes nothing.
        using (var wrongBody = await SendAsync(client, seeded, HttpMethod.Get, "/get-create", writeToken))
        {
            var raw = await wrongBody.Content.ReadAsStringAsync();
            Assert.True(wrongBody.StatusCode == HttpStatusCode.UnprocessableEntity,
                $"GET create with write token: {(int)wrongBody.StatusCode} {raw}");
            Assert.Equal("body_invalid", JsonDocument.Parse(raw).RootElement.GetProperty("code").GetString());
        }
        var afterWrite = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        Assert.Equal(before.Records, afterWrite.Records);
    }

    [Fact]
    public void Personal_tokens_are_recognised_by_scheme_or_token_id_not_by_a_scope_claim()
    {
        var service = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ServiceIdentityAuthentication.IdClaim, Guid.NewGuid().ToString()),
            new Claim("scope", "records:read"),
        ], ServiceIdentityAuthentication.Scheme));
        Assert.False(PersonalTokenScopes.IsPersonalToken(service));

        var token = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("scope", "records:read"),
        ], PersonalTokenScopes.AuthenticationScheme));
        Assert.True(PersonalTokenScopes.IsPersonalToken(token));

        var claimOnly = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("token_id", Guid.NewGuid().ToString()),
        ], "Test"));
        Assert.True(PersonalTokenScopes.IsPersonalToken(claimOnly));
    }

    [Fact]
    public async Task Async_endpoint_denies_read_only_and_write_only_token_polls_own_execution()
    {
        var seeded = await SeedAppAsync();
        var readToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:read");
        var writeToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:write");
        using var client = fixture.Factory.CreateClient();

        var before = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        using (var denied = await SendAsync(client, seeded, HttpMethod.Post, "/async-records", readToken,
                   new { amount = 12, note = "async" }, idempotencyKey: $"async-denied-{Guid.NewGuid():N}"))
        {
            var raw = await denied.Content.ReadAsStringAsync();
            Assert.True(denied.StatusCode == HttpStatusCode.Forbidden,
                $"read-only async: {(int)denied.StatusCode} {raw}");
            Assert.Equal("insufficient_scope", JsonDocument.Parse(raw).RootElement.GetProperty("code").GetString());
        }
        var afterDenied = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        Assert.Equal(before.Executions, afterDenied.Executions);
        Assert.Equal(before.Idempotency, afterDenied.Idempotency);
        Assert.Equal(before.Records, afterDenied.Records);

        Guid executionId;
        using (var accepted = await SendAsync(client, seeded, HttpMethod.Post, "/async-records", writeToken,
                   new { amount = 12, note = "async" }, idempotencyKey: $"async-ok-{Guid.NewGuid():N}"))
        {
            var raw = await accepted.Content.ReadAsStringAsync();
            Assert.True(accepted.StatusCode == HttpStatusCode.Accepted,
                $"write-only async: {(int)accepted.StatusCode} {raw}");
            executionId = JsonDocument.Parse(raw).RootElement.GetProperty("id").GetGuid();
        }
        var afterAccepted = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        Assert.Equal(before.Executions + 1, afterAccepted.Executions);
        Assert.Equal(before.Idempotency + 1, afterAccepted.Idempotency);

        using (var own = await SendRawAsync(client, seeded, HttpMethod.Get, $"/api/runtime/executions/{executionId}",
                   writeToken))
        {
            var raw = await own.Content.ReadAsStringAsync();
            Assert.True(own.StatusCode == HttpStatusCode.OK, $"own execution: {(int)own.StatusCode} {raw}");
            Assert.Equal(executionId, JsonDocument.Parse(raw).RootElement.GetProperty("id").GetGuid());
        }

        var strangerId = Guid.NewGuid();
        var strangerToken = await CreateTokenAsync(seeded.ApplicationId, strangerId, "records:read", "records:write");
        using (var foreign = await SendRawAsync(client, seeded, HttpMethod.Get,
                   $"/api/runtime/executions/{executionId}", strangerToken))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        // openapi.json and docs are allowed for a write-only token too.
        using (var openApi = await SendAsync(client, seeded, HttpMethod.Get, "/openapi.json", writeToken))
            Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        using (var docs = await SendAsync(client, seeded, HttpMethod.Get, "/docs", writeToken))
            Assert.Equal(HttpStatusCode.OK, docs.StatusCode);
    }

    [Fact]
    public async Task Replayed_idempotency_key_without_scope_is_403()
    {
        var seeded = await SeedAppAsync();
        var writeToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:write");
        var readToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId, "records:read");
        using var client = fixture.Factory.CreateClient();
        var key = $"replay-scope-{Guid.NewGuid():N}";
        var startId = Guid.NewGuid();

        using (var first = await SendAsync(client, seeded, HttpMethod.Post, "/disclosures/start", writeToken,
                   new { startId, data = new { amount = 5, note = "start" } }, idempotencyKey: key))
        {
            Assert.True(first.StatusCode == HttpStatusCode.Accepted,
                $"first start: {(int)first.StatusCode} {await first.Content.ReadAsStringAsync()}");
        }
        var before = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        using (var replay = await SendAsync(client, seeded, HttpMethod.Post, "/disclosures/start", readToken,
                   new { startId, data = new { amount = 5, note = "start" } }, idempotencyKey: key))
        {
            var raw = await replay.Content.ReadAsStringAsync();
            Assert.True(replay.StatusCode == HttpStatusCode.Forbidden,
                $"read-only replay: {(int)replay.StatusCode} {raw}");
            Assert.Equal("insufficient_scope", JsonDocument.Parse(raw).RootElement.GetProperty("code").GetString());
            Assert.Contains("records:write", JsonDocument.Parse(raw).RootElement.GetProperty("detail").GetString());
        }
        var after = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        Assert.Equal(before.Starts, after.Starts);
        Assert.Equal(before.Idempotency, after.Idempotency);
        Assert.Equal(before.Records, after.Records);
    }

    [Fact]
    public async Task Scope_never_widens_the_grant_or_role_checks()
    {
        var seeded = await SeedAppAsync();
        var writeToken = await CreateTokenAsync(seeded.ApplicationId, seeded.ActorId,
            "records:read", "records:write");
        using var client = fixture.Factory.CreateClient();
        var before = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        using var response = await SendAsync(client, seeded, HttpMethod.Post, "/ungranted", writeToken,
            new { amount = 12, note = "no grant" });
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
            $"ungranted create: {(int)response.StatusCode} {raw}");
        Assert.Equal("forbidden", JsonDocument.Parse(raw).RootElement.GetProperty("code").GetString());
        var after = await SnapshotAsync(seeded, Guid.Empty, Guid.Empty);
        Assert.Equal(before.Records, after.Records);
    }

    private sealed record Kind(string Name, string Needed, HttpMethod Method, string Path,
        Func<object>? Body, int SuccessStatus, bool NeedsRecord, bool NeedsTask);

    private sealed record Seeded(string Slug, Guid ApplicationId, Uri Origin, Guid ActorId, Guid RecordId);

    private sealed record Snapshot(int Starts, int Records, int Executions, int Idempotency,
        string TaskState = "", int RecordRevision = 0);

    private async Task<Seeded> SeedAppAsync()
    {
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        var slug = "ts" + Guid.NewGuid().ToString("N")[..10];
        var application = await applications.CreateAsync(slug, "Token Scope Test")
            ?? throw new InvalidOperationException("Could not create the Token Scope test Application.");
        var actorId = Guid.NewGuid();

        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.DataModel, "disclosures",
            ModelJson, 0);
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Form, "disclosure-step",
            FormJson, 0);
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.EntryPoint, "start-disclosure",
            """{"formKey":"disclosure-step","workflowKey":"disclosure-review","recordEntity":"disclosures"}""",
            0);
        var endpoints = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["workflow-start"] =
                """{"method":"POST","path":"workflow-start","mode":"workflow","target":{"workflow":"start-disclosure"},"async":false}""",
            ["start-disclosure.start"] =
                """{"method":"POST","path":"disclosures/start","mode":"start","target":{"workflowKey":"disclosure-review","entryPointKey":"start-disclosure"},"async":false,"idempotent":true}""",
            ["step-accept"] =
                """{"method":"POST","path":"disclosures/{id:guid}/review/accept","mode":"step","target":{"workflowKey":"disclosure-review","activityId":"activity-1","action":"Accept","formKey":"disclosure-step","formVersion":"1"},"async":false,"idempotent":true}""",
            ["records-get"] =
                """{"method":"GET","path":"records/{id:guid}","mode":"records","target":{"entity":"disclosures","operation":"get"},"async":false}""",
            ["records-query"] =
                """{"method":"GET","path":"records/query","mode":"records","target":{"entity":"disclosures","operation":"query"},"async":false}""",
            ["records-list"] =
                """{"method":"GET","path":"records/list","mode":"records","target":{"entity":"disclosures","operation":"list"},"async":false}""",
            ["records-create"] =
                """{"method":"POST","path":"records","mode":"records","target":{"entity":"disclosures","operation":"create"},"async":false}""",
            ["records-update"] =
                """{"method":"PUT","path":"records/{id:guid}","mode":"records","target":{"entity":"disclosures","operation":"update"},"async":false}""",
            ["records-get-create"] =
                """{"method":"GET","path":"get-create","mode":"records","target":{"entity":"disclosures","operation":"create"},"async":false}""",
            ["async-records-create"] =
                """{"method":"POST","path":"async-records","mode":"records","target":{"entity":"disclosures","operation":"create"},"async":true}""",
            ["ungranted-create"] =
                """{"method":"POST","path":"ungranted","mode":"records","target":{"entity":"disclosures","operation":"create"},"async":false}""",
        };
        foreach (var (key, content) in endpoints)
            await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.Endpoint, key, content, 0);

        var permissions = EndpointKeys.Select(key => new { action = "invoke", entity = key }).Cast<object>().ToList();
        permissions.AddRange(
        [
            new { action = "start", entity = "Workflow", field = "disclosure-review" },
            new { action = "read", entity = "disclosures" },
            new { action = "create", entity = "disclosures" },
            new { action = "update", entity = "disclosures" },
            new { action = "write", entity = "disclosures", field = "amount" },
            new { action = "write", entity = "disclosures", field = "note" },
        ]);
        await applications.SaveDraftAsync(application.Id, adminId, DefinitionKind.RolePermissions, "clerk",
            JsonSerializer.Serialize(new { permissions }), 0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        var releaseNo = await applications.PublishAsync(application.Id, adminId, "token-scope-test", drafts, [],
            cancellationToken: default,
            openApiBuilder: (nextReleaseNo, definitions) => OpenApiDocument.Build(application.Id, nextReleaseNo,
                application.Name, application.ApiMajor, definitions.Select(definition => new RouteEntry(
                    application.Id, definition.Key, definition.Method, definition.PathTemplate,
                    definition.Mode, definition.Target, definition.Async, definition.Idempotent)).ToArray()));
        Assert.NotNull(releaseNo);

        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(application.Id, actorId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(application.Id, "clerk", actorId);

        var seeded = new Seeded(slug, application.Id,
            new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}"), actorId, Guid.Empty);
        var recordId = await SeedRecordAsync(seeded);
        return seeded with { RecordId = recordId };
    }

    private static async Task<Guid> SeedRecordAsync(Seeded seeded)
    {
        var id = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, revision, data_model_version)
            VALUES ($1, $2, 'disclosures', '{"amount":500,"note":"seed"}'::jsonb, 1, 1)
            """, id, seeded.ApplicationId);
        return id;
    }

    private static async Task<Guid> SeedTaskAsync(Seeded seeded, Guid recordId)
    {
        var taskId = Guid.NewGuid();
        await AdminExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes, field_access)
            VALUES ($1, $2, $3, 'Review disclosure', 'Pending', $4, 'activity-1', 'exec-1',
                    'disclosure-step', 1, $5, '{Accept,Return}', '{}'::jsonb)
            """, taskId, seeded.ApplicationId, seeded.ActorId, $"inst-{taskId:N}", recordId);
        return taskId;
    }

    private async Task<string> CreateTokenAsync(Guid applicationId, Guid actorId, params string[] scopes)
    {
        var tokens = fixture.Factory.Services.GetRequiredService<IPersonalTokens>();
        var created = await tokens.CreateAsync(applicationId, actorId, $"scope-{Guid.NewGuid():N}", scopes,
            TimeSpan.FromDays(1), RolesHash);
        await fixture.Factory.Services.GetRequiredService<IUserStatusCache>()
            .SetAsync(actorId, enabled: true, RolesHash, DateTimeOffset.UtcNow);
        return created.Token;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, Seeded seeded, HttpMethod method,
        string path, string token, object? body = null, string? idempotencyKey = null) =>
        SendRawAsync(client, seeded, method, $"/api/runtime/{seeded.Slug}/v1{path}", token, body, idempotencyKey);

    private static Task<HttpResponseMessage> SendRawAsync(HttpClient client, Seeded seeded, HttpMethod method,
        string path, string token, object? body = null, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(method, new Uri(seeded.Origin, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static async Task<Snapshot> SnapshotAsync(Seeded seeded, Guid taskId, Guid recordId)
    {
        var starts = await AdminScalarAsync<long>(
            "SELECT count(*) FROM workflows.workflow_starts WHERE application_id = $1", seeded.ApplicationId);
        var records = await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1", seeded.ApplicationId);
        var executions = await AdminScalarAsync<long>(
            "SELECT count(*) FROM endpoints.executions WHERE application_id = $1", seeded.ApplicationId);
        var idempotency = await AdminScalarAsync<long>(
            "SELECT count(*) FROM endpoints.idempotency WHERE application_id = $1", seeded.ApplicationId);
        var taskState = taskId == Guid.Empty
            ? ""
            : await AdminScalarAsync<string>(
                "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", taskId);
        var recordRevision = recordId == Guid.Empty
            ? 0
            : await AdminScalarAsync<int>(
                "SELECT revision FROM records.business_records WHERE id = $1", recordId);
        return new Snapshot((int)starts, (int)records, (int)executions, (int)idempotency, taskState,
            recordRevision);
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
