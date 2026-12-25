using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Studio;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations.Activities;
using EgxGenesis.Modules.Workflows;
using Elsa.Workflows.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>Issue #90: Step Endpoints expose workflow entry points and human steps as
/// versioned runtime REST endpoints sharing Form + Data Model validation, outcome rules,
/// optimistic concurrency, person-only enforcement, Partner scoping, idempotency, OpenAPI,
/// and tamper-evident audit.</summary>
[Collection("Postgres")]
public sealed class StepEndpointTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = BffLoginFixture.PlatformOrigin;

    [Fact]
    public async Task Step_definition_published()
    {
        using var admin = await LoginAsync("sara.adel", "sara-dev-only", PlatformOrigin);
        var slug = "s" + Guid.NewGuid().ToString("N")[..12];
        using (var created = await SendDesignAsync(admin, HttpMethod.Post, "/api/admin/applications",
            new { slug, name = "Publish Step Endpoint App" }))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var applicationId = await ScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        var defs = fixture.Factory.Services.GetRequiredService<IDefinitions>();

        // Verify the Elsa HumanTaskActivity exposes Input<bool> Endpoint for Workflow authoring.
        Assert.Equal(typeof(Input<bool>), typeof(HumanTaskActivity).GetProperty(nameof(HumanTaskActivity.Endpoint))?.PropertyType);

        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.DataModel, "disclosures",
            """{"fields":[{"name":"note","type":"string"}]}""", 0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.Form, "disclosure-step",
            """{"title":"Step","name":"Step","entity":"disclosures","components":[{"type":"textfield","key":"note","label":"Note"}]}""", 0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.RolePermissions, "clerk",
            """{"permissions":[{"action":"invoke","entity":"disclosure-review.activity-1.accept"},{"action":"invoke","entity":"disclosure-review.activity-1.return"}]}""", 0);

        var workflowJson = $$$"""
            {
              "id": "disclosure-review",
              "root": {
                "type": "Elsa.Flowchart",
                "activities": [
                  {
                    "id": "activity-1",
                    "type": "HumanTaskActivity",
                    "taskName": {"expression": {"value": "Review"}},
                    "formKey": {"expression": {"value": "disclosure-step"}},
                    "assigneeId": {"expression": {"value": "{{{adminId}}}"}},
                    "allowedOutcomes": {"expression": {"value": ["Accept", "Return"]}},
                    "endpoint": {"expression": {"value": true}}
                  },
                  { "id": "done-accept", "type": "Elsa.Sequence" },
                  { "id": "done-return", "type": "Elsa.Sequence" }
                ],
                "connections": [
                  { "source": { "activity": "activity-1", "port": "Accept" }, "target": { "activity": "done-accept", "port": "In" } },
                  { "source": { "activity": "activity-1", "port": "Return" }, "target": { "activity": "done-return", "port": "In" } }
                ]
              }
            }
            """;
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.Workflow, "disclosure-review", workflowJson, 0);

        using var published = await SendDesignAsync(admin, HttpMethod.Post, $"/api/design/applications/{slug}/publish", new { });
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        foreach (var (actionSlug, actionName) in new[] { ("accept", "Accept"), ("return", "Return") })
        {
            var key = $"disclosure-review.activity-1.{actionSlug}";
            var draft = await defs.GetDraftAsync(applicationId, new(DefinitionKind.Endpoint, key));
            Assert.NotNull(draft);
            var doc = JsonDocument.Parse(draft.Content).RootElement;
            Assert.Equal("step", doc.GetProperty("mode").GetString());
            Assert.Equal("POST", doc.GetProperty("method").GetString());
            Assert.True(doc.GetProperty("idempotent").GetBoolean());
            var target = doc.GetProperty("target");
            Assert.Equal("disclosure-review", target.GetProperty("workflowKey").GetString());
            Assert.Equal("activity-1", target.GetProperty("activityId").GetString());
            Assert.Equal(actionName, target.GetProperty("action").GetString());
            Assert.Equal("disclosure-step", target.GetProperty("formKey").GetString());
            Assert.Equal("1", target.GetProperty("formVersion").GetString());
        }

        var manifestJson = await ScalarAsync<string>(
            "SELECT manifest::text FROM applications.releases WHERE application_id = $1 ORDER BY release_no DESC LIMIT 1",
            applicationId);
        using var manifest = JsonDocument.Parse(manifestJson);
        Assert.Equal(2, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        var endpointsInManifest = manifest.RootElement.GetProperty("definitions").EnumerateArray()
            .Where(d => d.GetProperty("kind").GetString() == "Endpoint")
            .Select(d => d.GetProperty("key").GetString()!)
            .ToArray();
        Assert.Contains("disclosure-review.activity-1.accept", endpointsInManifest);
        Assert.Contains("disclosure-review.activity-1.return", endpointsInManifest);
    }

    [Fact]
    public async Task Start_returns_202()
    {
        var seed = await SeedPublishedStepAppAsync(
            formContent: SimpleFormJson,
            modelContent: SimpleModelJson);

        var startId = Guid.NewGuid().ToString();
        using var client = fixture.Factory.CreateClient();
        using var response = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/start",
            seed.PersonalToken,
            idempotencyKey: "start-key-1",
            body: new { startId, data = new { amount = 250, note = "opened via api" } });

        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, raw);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(startId, doc.RootElement.GetProperty("startId").GetString());
        var recordId = doc.RootElement.GetProperty("recordId").GetGuid();
        Assert.NotEqual(Guid.Empty, recordId);

        var auditDetails = await ScalarAsync<string>(
            "SELECT details::text FROM audit.audit_records WHERE event_type = 'entry_point.started' AND details->>'startId' = $1 ORDER BY seq DESC LIMIT 1",
            startId);
        using var auditDoc = JsonDocument.Parse(auditDetails);
        Assert.Equal("amira.hassan", auditDoc.RootElement.GetProperty("username").GetString());
        Assert.Equal("start", auditDoc.RootElement.GetProperty("action").GetString());
        Assert.Equal(seed.TokenId.ToString(), auditDoc.RootElement.GetProperty("tokenId").GetString());
    }

    [Fact]
    public async Task Ui_and_api_share_validators()
    {
        var seed = await SeedPublishedStepAppAsync(
            formContent: ValidatedFormJson,
            modelContent: """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"}]}""");

        using var browser = await LoginAsync("amira.hassan", "amira-dev-only", seed.AppOrigin);
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser, seed.AppOrigin);

        using var uiRequest = new HttpRequestMessage(HttpMethod.Post,
            new Uri(seed.AppOrigin, $"/api/tasks/{seed.TaskId}/complete"))
        {
            Content = JsonContent.Create(new
            {
                applicationId = seed.ApplicationId,
                revision = 1,
                outcome = "Accept",
                data = new { note = "no", amount = 10 },
            }),
        };
        uiRequest.Headers.Add("X-CSRF-Token", csrf);
        using var uiResponse = await browser.SendAsync(uiRequest);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, uiResponse.StatusCode);
        var uiErrors = await ReadErrorsAsync(uiResponse);
        Assert.Equal(["min"], uiErrors["amount"]);
        Assert.Equal(["minLength"], uiErrors["note"]);

        using var apiClient = fixture.Factory.CreateClient();
        using var apiResponse = await SendRuntimeAsync(
            apiClient,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "ui-api-val-1",
            body: new { revision = 1, outcome = "Accept", data = new { note = "no", amount = 10 } });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, apiResponse.StatusCode);
        var apiErrors = await ReadErrorsAsync(apiResponse);
        Assert.Equal(uiErrors.Keys.Order(), apiErrors.Keys.Order());
        foreach (var (field, messages) in uiErrors)
            Assert.Equal(messages, apiErrors[field]);

        Assert.Equal("Pending:1", await ScalarAsync<string>(
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));
    }

    [Fact]
    public async Task Step_endpoint_honours_field_access()
    {
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson,
            fieldAccess: """{"amount":"read"}""");
        using var client = fixture.Factory.CreateClient();

        using var response = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "sfa-endpoint-1",
            body: new { revision = 1, outcome = "Accept", data = new { amount = 900, note = "via api" } });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = await ReadErrorsAsync(response);
        Assert.Equal(["field_not_writable_on_step"], errors["amount"]);
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));
        Assert.Equal(500, await ScalarAsync<int>(
            "SELECT (data->>'amount')::int FROM records.business_records WHERE id = $1", seed.RecordId));
    }

    [Fact]
    public async Task Disallowed_outcome_400()
    {
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson);
        using var client = fixture.Factory.CreateClient();

        // Outcome outside allowed_outcomes AND not matching target.action ("Accept")
        using var unknown = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "outcome-1",
            body: new { revision = 1, outcome = "Approve", data = new { note = "valid note" } });

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using (var doc = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync()))
        {
            Assert.Equal("disallowed_outcome", doc.RootElement.GetProperty("error").GetString());
            var allowed = doc.RootElement.GetProperty("allowed").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["Accept", "Return"], allowed);
        }

        // Valid task outcome ("Return"), but posted to the "Accept" Step Endpoint
        using var mismatched = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "outcome-2",
            body: new { revision = 1, outcome = "Return", data = new { note = "valid note" } });

        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        using (var doc = JsonDocument.Parse(await mismatched.Content.ReadAsStringAsync()))
            Assert.Equal("disallowed_outcome", doc.RootElement.GetProperty("error").GetString());

        Assert.Equal("Pending:1", await ScalarAsync<string>(
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));
    }

    [Fact]
    public async Task Out_of_order_409()
    {
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson);
        using var client = fixture.Factory.CreateClient();

        // 1. Wrong step: task is open on activity-1, caller invokes activity-2 endpoint.
        using var wrongStep = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/second",
            seed.PersonalToken,
            idempotencyKey: "ooo-1",
            body: new { revision = 1, outcome = "Accept", data = new { note = "wrong step" } });

        Assert.Equal(HttpStatusCode.Conflict, wrongStep.StatusCode);
        using (var doc = JsonDocument.Parse(await wrongStep.Content.ReadAsStringAsync()))
        {
            Assert.Equal("out_of_order", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("revision").GetInt32());
        }

        // 2. Stale revision on the active step.
        using var staleRev = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "ooo-2",
            body: new { revision = 99, outcome = "Accept", data = new { note = "stale rev" } });

        Assert.Equal(HttpStatusCode.Conflict, staleRev.StatusCode);
        using (var doc = JsonDocument.Parse(await staleRev.Content.ReadAsStringAsync()))
        {
            Assert.Equal("out_of_order", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("revision").GetInt32());
        }
    }

    [Fact]
    public async Task Audit_names_the_person()
    {
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson);
        using var client = fixture.Factory.CreateClient();

        using var response = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "audit-person-1",
            body: new { revision = 1, outcome = "Accept", data = new { amount = 750, note = "Approved by person" } });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(seed.TaskId, doc.RootElement.GetProperty("taskId").GetGuid());
            Assert.Equal(2, doc.RootElement.GetProperty("revision").GetInt32());
            Assert.Equal("Accept", doc.RootElement.GetProperty("outcome").GetString());
        }

        string? actor = null;
        string? detailsJson = null;
        await using (var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT actor, occurred_at, details::text FROM audit.audit_records WHERE event_type = 'human_task.completed' AND details->>'humanTaskId' = $1 ORDER BY seq DESC LIMIT 1",
                conn);
            cmd.Parameters.AddWithValue(seed.TaskId.ToString());
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "Expected human_task.completed audit row");
            actor = reader.GetString(0);
            Assert.NotEqual(default, reader.GetFieldValue<DateTimeOffset>(1));
            detailsJson = reader.GetString(2);
        }

        Assert.Equal(seed.ActorId.ToString(), actor);
        using var details = JsonDocument.Parse(detailsJson!);
        Assert.Equal(seed.ApplicationId.ToString(), details.RootElement.GetProperty("applicationId").GetString());
        Assert.Equal(seed.TaskId.ToString(), details.RootElement.GetProperty("humanTaskId").GetString());
        Assert.Equal("2", details.RootElement.GetProperty("revision").GetString());
        Assert.Equal("Accept", details.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("amira.hassan", details.RootElement.GetProperty("username").GetString());
        Assert.Equal(seed.TokenId.ToString(), details.RootElement.GetProperty("tokenId").GetString());
    }

    [Theory]
    [InlineData("start")]
    [InlineData("step")]
    public async Task Service_refused(string mode)
    {
        var partnerId = await fixture.SeedPartnerAsync("Step Service Partner " + mode);
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson, partnerId: partnerId);

        var svcKey = "svc-step-" + Guid.NewGuid().ToString("N")[..8];
        var svcClientId = svcKey;
        await fixture.Factory.Services.GetRequiredService<IKeycloakServiceClients>().EnsureAsync(svcClientId);
        var identities = fixture.Factory.Services.GetRequiredService<IServiceIdentities>();
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        var svc = await identities.CreateAsync(svcKey, "Step Service " + mode, svcClientId, partnerId);

        var endpointKey = mode == "start"
            ? "disclosure-review.start"
            : "disclosure-review.activity-1.accept";
        await identities.GrantAsync(svc.Id, seed.ApplicationId, endpointKey, crossPartner: false, actorId: adminId);

        var relativePath = mode == "start"
            ? "disclosures/start"
            : $"disclosures/{seed.RecordId}/review/accept";
        var fullUrl = $"/api/runtime/{seed.Slug}/v1/{relativePath}";
        object payload = mode == "start"
            ? new { startId = Guid.NewGuid().ToString(), data = new { amount = 250 } }
            : new { revision = 1, outcome = "Accept", data = new { note = "service try" } };

        var (httpClient, token) = await fixture.ServiceClientAsync(svcKey);
        using (httpClient)
        {
            using var httpResponse = await SendRuntimeAsync(
                httpClient,
                seed.AppOrigin,
                HttpMethod.Post,
                fullUrl,
                token,
                idempotencyKey: "svc-http-" + mode,
                body: payload);
            Assert.Equal(HttpStatusCode.Forbidden, httpResponse.StatusCode);
            using var doc = JsonDocument.Parse(await httpResponse.Content.ReadAsStringAsync());
            Assert.Equal("service_cannot_act_on_tasks", doc.RootElement.GetProperty("error").GetString());
        }

        var caller = fixture.Factory.Services.GetRequiredService<IEndpointCaller>();
        var inProcess = await caller.CallAsync(svcKey, seed.Slug, relativePath, JsonSerializer.Serialize(payload));
        Assert.Equal(StatusCodes.Status403Forbidden, inProcess.StatusCode);
        using var inDoc = JsonDocument.Parse(inProcess.Body);
        Assert.Equal("service_cannot_act_on_tasks", inDoc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Foreign_partner_404()
    {
        var partnerA = await fixture.SeedPartnerAsync("Step Partner A");
        var partnerB = await fixture.SeedPartnerAsync("Step Partner B");
        var seed = await SeedPublishedStepAppAsync(
            formContent: SimpleFormJson,
            modelContent: SimpleModelJson,
            partnerId: partnerA);

        await ExecuteAsync(
            """
            INSERT INTO access.partner_users (user_id, partner_id)
            VALUES ($1, $2)
            ON CONFLICT (user_id) DO UPDATE SET partner_id = EXCLUDED.partner_id
            """, seed.ActorId, partnerB);
        try
        {
            using var client = fixture.Factory.CreateClient();
            using var response = await SendRuntimeAsync(
                client,
                seed.AppOrigin,
                HttpMethod.Post,
                $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
                seed.PersonalToken,
                idempotencyKey: "foreign-partner-1",
                body: new { revision = 1, outcome = "Accept", data = new { note = "cross partner" } });

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("task_not_found", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal("Pending:1", await ScalarAsync<string>(
                "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));

            // Negative test: Personal Token scoped to this Application fails on a foreign Application host.
            using var foreignAppResponse = await SendRuntimeAsync(
                client,
                BffLoginFixture.HrOrigin,
                HttpMethod.Post,
                $"/api/runtime/hr/v1/disclosures/{seed.RecordId}/review/accept",
                seed.PersonalToken,
                idempotencyKey: "foreign-app-1",
                body: new { revision = 1, outcome = "Accept", data = new { note = "wrong app" } });
            Assert.Equal(HttpStatusCode.Unauthorized, foreignAppResponse.StatusCode);
        }
        finally
        {
            await ExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", seed.ActorId);
        }
    }

    [Fact]
    public async Task Replay_acts_once()
    {
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson);
        using var client = fixture.Factory.CreateClient();
        var url = $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept";
        var body = new { revision = 1, outcome = "Accept", data = new { amount = 900, note = "idempotent complete" } };

        // Negative checks: missing and malformed Idempotency-Key return 400.
        using (var missing = await SendRuntimeAsync(client, seed.AppOrigin, HttpMethod.Post, url, seed.PersonalToken, idempotencyKey: null, body: body))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var malformed = await SendRuntimeAsync(client, seed.AppOrigin, HttpMethod.Post, url, seed.PersonalToken, idempotencyKey: "bad key!", body: body))
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        using var first = await SendRuntimeAsync(client, seed.AppOrigin, HttpMethod.Post, url, seed.PersonalToken,
            idempotencyKey: "step-replay-key-1", body: body);
        var firstJson = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, firstJson);

        using var second = await SendRuntimeAsync(client, seed.AppOrigin, HttpMethod.Post, url, seed.PersonalToken,
            idempotencyKey: "step-replay-key-1", body: body);
        var secondJson = await second.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(firstJson, secondJson);

        // Same Idempotency-Key with a different payload returns 422 idempotency_key_reused.
        using var reused = await SendRuntimeAsync(client, seed.AppOrigin, HttpMethod.Post, url, seed.PersonalToken,
            idempotencyKey: "step-replay-key-1",
            body: new { revision = 1, outcome = "Accept", data = new { amount = 901, note = "mutated" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);

        Assert.Equal("Completed:2", await ScalarAsync<string>(
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT revision FROM records.business_records WHERE id = $1", seed.RecordId));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'human_task.completed' AND details->>'humanTaskId' = $1",
            seed.TaskId.ToString()));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = $1", seed.TaskId));
    }

    [Fact]
    public async Task OpenApi_lists_step_endpoint()
    {
        var seed = await SeedPublishedStepAppAsync(formContent: SimpleFormJson, modelContent: SimpleModelJson);
        using var client = fixture.Factory.CreateClient();

        using var response = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Get,
            $"/api/runtime/{seed.Slug}/v1/openapi.json",
            seed.PersonalToken);

        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, raw);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var scheme = root.GetProperty("components").GetProperty("securitySchemes").GetProperty("RuntimeBearer");
        Assert.Equal("http", scheme.GetProperty("type").GetString());
        Assert.Equal("bearer", scheme.GetProperty("scheme").GetString());

        var paths = root.GetProperty("paths");
        var startOp = paths.GetProperty("/disclosures/start").GetProperty("post");
        Assert.Equal("start-disclosure.start", startOp.GetProperty("operationId").GetString());
        var startProps = startOp.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").GetProperty("properties");
        Assert.True(startProps.TryGetProperty("startId", out _));
        Assert.True(startProps.TryGetProperty("data", out _));
        var startResponses = startOp.GetProperty("responses");
        foreach (var status in new[] { "202", "400", "403", "404", "422" })
            Assert.True(startResponses.TryGetProperty(status, out _), $"Expected {status} on start OpenAPI");

        var stepOp = paths.GetProperty("/disclosures/{id}/review/accept").GetProperty("post");
        Assert.Equal("disclosure-review.activity-1.accept", stepOp.GetProperty("operationId").GetString());
        var stepProps = stepOp.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema").GetProperty("properties");
        Assert.True(stepProps.TryGetProperty("revision", out _));
        Assert.True(stepProps.TryGetProperty("outcome", out _));
        Assert.True(stepProps.TryGetProperty("data", out _));
        var stepResponses = stepOp.GetProperty("responses");
        foreach (var status in new[] { "200", "400", "403", "404", "409", "422" })
            Assert.True(stepResponses.TryGetProperty(status, out _), $"Expected {status} on step OpenAPI");
    }

    private const string SimpleModelJson =
        """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"}]}""";

    private const string SimpleFormJson =
        """
        {"title":"Disclosure Step","name":"DisclosureStep","entity":"disclosures","components":[
          {"type":"number","key":"amount","label":"Amount"},
          {"type":"textfield","key":"note","label":"Note"},
          {"type":"button","key":"submit","action":"submit","label":"Submit"}
        ]}
        """;

    private const string ValidatedFormJson =
        """
        {"title":"Disclosure Step","name":"DisclosureStep","entity":"disclosures","components":[
          {"type":"number","key":"amount","label":"Amount","validate":{"min":100}},
          {"type":"textfield","key":"note","label":"Note","validate":{"required":true,"minLength":5}},
          {"type":"button","key":"submit","action":"submit","label":"Submit"}
        ]}
        """;

    private const string GridRowId = "a1f4a4a4-1111-4444-8444-000000000001";
    private const string GridModelJson =
        """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"},{"name":"lines","type":"list","maxRows":5,"fields":[{"name":"sku","type":"string"},{"name":"amount","type":"number"},{"name":"note","type":"string"}]}]}""";
    private const string GridFormJson =
        """
        {"title":"Disclosure Step","name":"DisclosureStep","entity":"disclosures","components":[
          {"type":"datagrid","key":"lines","validate":{"minLength":0,"maxLength":5},"components":[
            {"type":"textfield","key":"sku","label":"SKU"},
            {"type":"number","key":"amount","label":"Amount"},
            {"type":"textfield","key":"note","label":"Note"}
          ]},
          {"type":"button","key":"submit","action":"submit","label":"Submit"}
        ]}
        """;
    private const string GridPermissions =
        """,{"action":"read","entity":"disclosures","field":"lines"},{"action":"write","entity":"disclosures","field":"lines"},{"action":"read","entity":"disclosures","field":"lines.sku"},{"action":"write","entity":"disclosures","field":"lines.sku"},{"action":"read","entity":"disclosures","field":"lines.amount"},{"action":"write","entity":"disclosures","field":"lines.amount"},{"action":"read","entity":"disclosures","field":"lines.note"},{"action":"write","entity":"disclosures","field":"lines.note"}""";

    [Fact]
    public async Task Step_endpoint_refuses_changed_grid_child_without_child_write()
    {
        var seed = await SeedPublishedStepAppAsync(
            formContent: GridFormJson,
            modelContent: GridModelJson,
            fieldAccess: """{"lines":"write","lines.amount":"read"}""",
            extraPermissions: GridPermissions,
            recordData: $$"""{"lines":[{"_rowId":"{{GridRowId}}","sku":"A","amount":10,"note":"stored"}]}""");
        using var client = fixture.Factory.CreateClient();

        using var response = await SendRuntimeAsync(
            client,
            seed.AppOrigin,
            HttpMethod.Post,
            $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
            seed.PersonalToken,
            idempotencyKey: "grid-step-endpoint-1",
            body: new
            {
                revision = 1,
                outcome = "Accept",
                data = new
                {
                    lines = new[]
                    {
                        new { _rowId = GridRowId, sku = "A", amount = 99, note = "stored" },
                    },
                },
            });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = await ReadErrorsAsync(response);
        Assert.Equal(["field_not_writable_on_step"], errors["lines.amount"]);
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));
        Assert.Equal(10, await ScalarAsync<int>(
            "SELECT (data->'lines'->0->>'amount')::int FROM records.business_records WHERE id = $1", seed.RecordId));
    }

    [Fact]
    public async Task Step_endpoint_refuses_hidden_grid_child_right_and_wrong_guesses_alike()
    {
        var seed = await SeedPublishedStepAppAsync(
            formContent: GridFormJson,
            modelContent: GridModelJson,
            fieldAccess: """{"lines":"write","lines.amount":"hidden"}""",
            extraPermissions: GridPermissions,
            recordData: $$"""{"lines":[{"_rowId":"{{GridRowId}}","sku":"A","amount":10,"note":"stored"}]}""");
        using var client = fixture.Factory.CreateClient();

        foreach (var guess in new[] { 10, 99 })
        {
            using var response = await SendRuntimeAsync(
                client,
                seed.AppOrigin,
                HttpMethod.Post,
                $"/api/runtime/{seed.Slug}/v1/disclosures/{seed.RecordId}/review/accept",
                seed.PersonalToken,
                idempotencyKey: $"grid-step-guess-{guess}",
                body: new
                {
                    revision = 1,
                    outcome = "Accept",
                    data = new
                    {
                        lines = new[]
                        {
                            new { _rowId = GridRowId, sku = "A", amount = guess, note = "stored" },
                        },
                    },
                });

            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var errors = await ReadErrorsAsync(response);
            Assert.Equal(["field_not_writable_on_step"], errors["lines.amount"]);
        }
        Assert.Equal("Pending:1", await ScalarAsync<string>(
            "SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = $1", seed.TaskId));
        Assert.Equal(10, await ScalarAsync<int>(
            "SELECT (data->'lines'->0->>'amount')::int FROM records.business_records WHERE id = $1", seed.RecordId));
    }

    private sealed record SeededStepApp(
        string Slug,
        Guid ApplicationId,
        Uri AppOrigin,
        Guid ActorId,
        Guid RecordId,
        Guid TaskId,
        string PersonalToken,
        Guid TokenId);

    private async Task<SeededStepApp> SeedPublishedStepAppAsync(
        string formContent,
        string modelContent,
        Guid? partnerId = null,
        string fieldAccess = "{}",
        string extraPermissions = "",
        string? recordData = null)
    {
        using var admin = await LoginAsync("sara.adel", "sara-dev-only", PlatformOrigin);
        var slug = "s" + Guid.NewGuid().ToString("N")[..12];
        using (var created = await SendDesignAsync(admin, HttpMethod.Post, "/api/admin/applications",
            new { slug, name = "Step Endpoint App" }))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var applicationId = await ScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        using var amira = await LoginAsync("amira.hassan", "amira-dev-only", PlatformOrigin);
        var actorId = await fixture.Realm.GetUserIdAsync("amira.hassan");

        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.DataModel, "disclosures", modelContent, 0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.Form, "disclosure-step", formContent, 0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.EntryPoint, "start-disclosure",
            """{"formKey":"disclosure-step","workflowKey":"disclosure-review","recordEntity":"disclosures"}""", 0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.Endpoint, "disclosure-review.start",
            """{"method":"POST","path":"disclosures/start","mode":"start","target":{"workflowKey":"disclosure-review","entryPointKey":"start-disclosure"},"async":false,"idempotent":true}""",
            0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.Endpoint, "disclosure-review.activity-1.accept",
            """{"method":"POST","path":"disclosures/{id:guid}/review/accept","mode":"step","target":{"workflowKey":"disclosure-review","activityId":"activity-1","action":"Accept","formKey":"disclosure-step","formVersion":"1"},"async":false,"idempotent":true}""",
            0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.Endpoint, "disclosure-review.activity-2.accept",
            """{"method":"POST","path":"disclosures/{id:guid}/review/second","mode":"step","target":{"workflowKey":"disclosure-review","activityId":"activity-2","action":"Accept","formKey":"disclosure-step","formVersion":"1"},"async":false,"idempotent":true}""",
            0);
        await apps.SaveDraftAsync(applicationId, adminId, DefinitionKind.RolePermissions, "clerk",
            $$"""
            {"permissions":[
              {"action":"invoke","entity":"disclosure-review.start"},
              {"action":"invoke","entity":"disclosure-review.activity-1.accept"},
              {"action":"invoke","entity":"disclosure-review.activity-2.accept"},
              {"action":"start","entity":"Workflow","field":"disclosure-review"},
              {"action":"read","entity":"disclosures"},
              {"action":"create","entity":"disclosures"},
              {"action":"update","entity":"disclosures"},
              {"action":"write","entity":"disclosures","field":"amount"},
              {"action":"write","entity":"disclosures","field":"note"}{{extraPermissions}}
            ]}
            """, 0);

        using (var published = await SendDesignAsync(admin, HttpMethod.Post, $"/api/design/applications/{slug}/publish", new { }))
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "clerk", actorId);

        var recordId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO records.business_records (id, application_id, entity, data, revision, data_model_version, partner_owner_id)
            VALUES ($1, $2, 'disclosures', $4::jsonb, 1, 1, $3)
            """, recordId, applicationId, (object?)partnerId ?? DBNull.Value,
            recordData ?? """{"amount":500,"note":"initial"}""");

        var taskId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, state, workflow_instance_id, activity_id,
                 activity_instance_id, form_key, form_version, record_id, allowed_outcomes, partner_owner_id,
                 field_access)
            VALUES ($1, $2, $3, 'Review disclosure', 'Pending', $4, 'activity-1', 'exec-1',
                    'disclosure-step', 1, $5, '{Accept,Return}', $6, $7::jsonb)
            """, taskId, applicationId, actorId, $"inst-{taskId:N}", recordId, (object?)partnerId ?? DBNull.Value,
            fieldAccess);

        var tokens = fixture.Factory.Services.GetRequiredService<IPersonalTokens>();
        var createdToken = await tokens.CreateAsync(applicationId, actorId, "step-api-token",
            ["endpoints:invoke"], TimeSpan.FromDays(7), ApplicationRolesHash.Compute([], []));

        return new SeededStepApp(
            slug,
            applicationId,
            new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}"),
            actorId,
            recordId,
            taskId,
            createdToken.Token,
            createdToken.Id);
    }

    private async Task<HttpClient> LoginAsync(string username, string password, Uri origin)
    {
        var browser = fixture.CreateBrowser();
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} at {origin} did not complete.");
        return browser;
    }

    private static async Task<HttpResponseMessage> SendDesignAsync(HttpClient browser, HttpMethod method, string path, object? body = null)
    {
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser, PlatformOrigin);
        using var request = new HttpRequestMessage(method, new Uri(PlatformOrigin, path))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return await browser.SendAsync(request);
    }

    private static Task<HttpResponseMessage> SendRuntimeAsync(HttpClient client, Uri origin, HttpMethod method,
        string path, string bearerToken, string? idempotencyKey = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(origin, path))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Authorization = new("Bearer", bearerToken);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static async Task<Dictionary<string, string[]>> ReadErrorsAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("errors", out var errorsElement), $"Expected 'errors' in: {json}");
        return errorsElement.EnumerateObject().ToDictionary(
            p => p.Name,
            p => p.Value.EnumerateArray().Select(v => v.GetString()!).ToArray(),
            StringComparer.Ordinal);
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object?[] parameters)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var parameter in parameters)
            cmd.Parameters.AddWithValue(parameter ?? DBNull.Value);
        var scalar = await cmd.ExecuteScalarAsync();
        return scalar is DBNull or null ? default! : (T)scalar;
    }

    private static async Task ExecuteAsync(string sql, params object?[] parameters)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var parameter in parameters)
            cmd.Parameters.AddWithValue(parameter ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
