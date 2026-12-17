using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;
using EgxGenesis.Persistence;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// #95 (ADR-0040): retries by operation type, the data_operation Incident, its audited
/// operator actions and the four Workflow feeds. The test host is the real API with a
/// cookie-session test handler and a fake Data Source connector.
/// </summary>
[Collection("Postgres")]
public sealed class IncidentTests(SharedTablesFixture db, IncidentApiFixture api)
    : IClassFixture<SharedTablesFixture>, IClassFixture<IncidentApiFixture>
{
    private static readonly Guid Admin = IncidentApiFixture.AdminUserId;

    [Fact]
    public async Task Non_idempotent_failure_creates_one_incident_and_no_retry()
    {
        await db.ResetDataAsync();
        var connector = new IncidentConnector { Outcome = OperationOutcome.Timeout };
        var app = Guid.NewGuid();
        var policy = new RetryPolicy(connector, IncidentsFor(db));
        var context = new OperationIncidentContext(app, "invoices.create",
            Guid.NewGuid(), "activity-1");

        var result = await policy.ExecuteAsync(Operation(idempotent: false), Input(), context);

        Assert.Equal(OperationOutcome.Timeout, result.Outcome);
        Assert.Equal(1, connector.Calls);
        Assert.Equal("outcome_uncertain", await db.AdminQuerySingleAsync<string>(
            "SELECT detail->>'outcome' FROM integrations.incidents WHERE kind = 'data_operation'"));
        Assert.Equal("timeout", await db.AdminQuerySingleAsync<string>(
            "SELECT detail->>'errorCode' FROM integrations.incidents WHERE kind = 'data_operation'"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM integrations.incidents WHERE kind = 'data_operation'"));
    }

    [Theory]
    [InlineData(OperationOutcome.Timeout, "timeout", true)]
    [InlineData(OperationOutcome.Refused, "refused", true)]
    [InlineData(OperationOutcome.SourceError, "source_error", false)]
    [InlineData(OperationOutcome.InvalidResult, "invalid_result", false)]
    public async Task Retry_then_exhaust(OperationOutcome failure, string errorCode, bool readOnly)
    {
        await db.ResetDataAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
        var connector = new IncidentConnector { Outcome = failure };
        var policy = new RetryPolicy(connector, IncidentsFor(db, clock), clock);
        var app = Guid.NewGuid();
        var operation = Operation(idempotent: true, readOnly: readOnly);

        var task = policy.ExecuteAsync(operation, Input(),
            new OperationIncidentContext(app, "invoices.write", Guid.NewGuid(), "activity-1"));
        while (!task.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
        var result = await task;

        Assert.Equal(failure, result.Outcome);
        Assert.Equal(5, connector.Calls);
        Assert.Equal("retries_exhausted", await db.AdminQuerySingleAsync<string>(
            "SELECT detail->>'outcome' FROM integrations.incidents"));
        Assert.Equal(errorCode, await db.AdminQuerySingleAsync<string>(
            "SELECT detail->>'errorCode' FROM integrations.incidents"));
        Assert.Equal(5, await db.AdminQuerySingleAsync<int>(
            "SELECT attempt FROM integrations.incidents"));
    }

    [Fact]
    public async Task Secret_store_outage_maps_to_secret_store_unavailable()
    {
        await db.ResetDataAsync();
        var connector = new IncidentConnector { Outcome = OperationOutcome.Refused, ErrorCode = "secret_store_unavailable" };
        var policy = new RetryPolicy(connector, IncidentsFor(db));
        var app = Guid.NewGuid();

        await policy.ExecuteAsync(Operation(idempotent: false), Input(),
            new OperationIncidentContext(app, "invoices.create", Guid.NewGuid(), "activity-1"));

        Assert.Equal("secret_store_unavailable", await db.AdminQuerySingleAsync<string>(
            "SELECT detail->>'errorCode' FROM integrations.incidents"));
    }

    [Fact]
    public async Task Retry_only_retries_reads_and_idempotent_writes()
    {
        await db.ResetDataAsync();
        var connector = new IncidentConnector { Outcome = OperationOutcome.Timeout };
        var policy = new RetryPolicy(connector, IncidentsFor(db));
        var app = Guid.NewGuid();

        // A non-idempotent write gets one attempt; the same operation marked idempotent gets five.
        await policy.ExecuteAsync(Operation(idempotent: false), Input(),
            new OperationIncidentContext(app, "write.once", Guid.NewGuid(), "a1"));
        Assert.Equal(1, connector.Calls);
        connector.Calls = 0;
        var clock = new FakeTimeProvider();
        var retryPolicy = new RetryPolicy(connector, IncidentsFor(db, clock), clock);
        var task = retryPolicy.ExecuteAsync(Operation(idempotent: true), Input(),
            new OperationIncidentContext(app, "write.twice", Guid.NewGuid(), "a2"));
        while (!task.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }
        await task;
        Assert.Equal(5, connector.Calls);
    }

    [Fact]
    public async Task Incident_survives_failed_transaction()
    {
        await db.ResetDataAsync();
        var app = Guid.NewGuid();
        var incidents = IncidentsFor(db);
        await using (var outer = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("integrations"), "egx_integrations", app, null,
            PartnerScope.Internal))
        {
            await using (var rolledBack = new NpgsqlCommand(
                "INSERT INTO integrations.incidents (application_id, kind, source_key) VALUES ($1, 'start_failed', 'rolled-back')",
                outer.Connection, outer.Transaction))
            {
                rolledBack.Parameters.AddWithValue(app);
                await rolledBack.ExecuteNonQueryAsync();
            }
            await incidents.OpenAsync(app, Source("data_operation", "kept", app));
            await outer.Transaction.RollbackAsync();
        }

        Assert.Equal("data_operation:" + app + ":kept", await db.AdminQuerySingleAsync<string>(
            "SELECT source_key FROM integrations.incidents"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM integrations.incidents"));
    }

    [Fact]
    public async Task No_values_in_detail()
    {
        await db.ResetDataAsync();
        const string inputValue = "SENSITIVE-INPUT-VALUE";
        const string outputValue = "SENSITIVE-OUTPUT-VALUE";
        const string credential = "hunter2-secret-token";
        var connector = new IncidentConnector
        {
            Outcome = OperationOutcome.SourceError,
            Message = credential,
            Rows = [new Dictionary<string, object?> { ["secret"] = outputValue }],
        };
        var policy = new RetryPolicy(connector, IncidentsFor(db));
        var app = Guid.NewGuid();

        await policy.ExecuteAsync(Operation(idempotent: false),
            new Dictionary<string, object?> { ["invoice"] = inputValue },
            new OperationIncidentContext(app, "invoices.create", Guid.NewGuid(), "activity-1"));

        var details = await db.AdminQuerySingleAsync<string>(
            "SELECT detail::text FROM integrations.incidents");
        using var document = JsonDocument.Parse(details);
        Assert.Equal(
            new[] { "errorCode", "outcome" },
            document.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.DoesNotContain(inputValue, details);
        Assert.DoesNotContain(outputValue, details);
        Assert.DoesNotContain(credential, details);
        Assert.DoesNotContain("hunter2", details);

        var listed = await IncidentsFor(db).ListAsync(app, 50, null);
        var detail = Assert.Single(listed).Detail;
        Assert.DoesNotContain(inputValue, detail.RootElement.GetRawText());
        Assert.Equal("source_error", detail.RootElement.GetProperty("errorCode").GetString());
    }

    [Theory]
    [InlineData("data_operation")]
    [InlineData("activity_faulted")]
    [InlineData("start_failed")]
    [InlineData("resume_failed")]
    public async Task Each_feed_opens_one_incident(string feed)
    {
        await db.ResetDataAsync();
        var appId = Guid.NewGuid();
        var workflowInstanceId = Guid.NewGuid().ToString("N");
        var activityId = "activity-" + Guid.NewGuid().ToString("N")[..8];
        switch (feed)
        {
            case "data_operation":
            {
                var connector = new IncidentConnector { Outcome = OperationOutcome.Timeout };
                var policy = new RetryPolicy(connector, IncidentsFor(db));
                var context = new OperationIncidentContext(appId, "invoices.create",
                    Guid.NewGuid(), activityId);
                await policy.ExecuteAsync(Operation(idempotent: false), Input(), context);
                // A repeated event for the same source updates the one open Incident.
                await policy.ExecuteAsync(Operation(idempotent: false), Input(), context);
                Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
                    "SELECT count(*) FROM integrations.incidents WHERE kind = 'data_operation'"));
                break;
            }
            case "activity_faulted":
            {
                await using var provider = ActivityProvider();
                var applications = provider.GetRequiredService<IApplications>();
                var app = (await applications.CreateAsync("feed-act-" + Guid.NewGuid().ToString("N")[..10],
                    "Feed Activity"))!;
                appId = app.Id;
                await applications.SaveDraftAsync(app.Id, Admin, DefinitionKind.Rule, "broken",
                    """{"op":"nope","args":[]}""", 0);
                var release = await applications.PublishAsync(app.Id, Admin, "test",
                    await applications.GetChangedDraftsAsync(app.Id), []);
                await RunFaultingRuleAsync(provider, app.Id, release!.Value);
                Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
                    "SELECT count(*) FROM integrations.incidents WHERE kind = 'activity_faulted'"));
                Assert.StartsWith("activity:", await db.AdminQuerySingleAsync<string>(
                    "SELECT source_key FROM integrations.incidents"));
                break;
            }
            case "start_failed":
            {
                await using var provider = StartProvider();
                var applications = provider.GetRequiredService<IApplications>();
                var app = (await applications.CreateAsync("feed-start-" + Guid.NewGuid().ToString("N")[..10],
                    "Feed Start"))!;
                appId = app.Id;
                var requester = Guid.NewGuid();
                var startId = Guid.NewGuid();
                await db.AdminExecuteAsync($"""
                    INSERT INTO workflows.workflow_starts
                        (application_id, requester_id, start_id, entry_point, release_no, state)
                    VALUES ('{appId}', '{requester}', '{startId}', 'missing', 1, 'Reserved')
                    """);
                var processor = provider.GetRequiredService<IWorkflowStartProcessor>();
                Assert.True(await processor.ProcessAsync(appId, requester, startId));
                Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
                    "SELECT count(*) FROM integrations.incidents WHERE kind = 'start_failed'"));
                Assert.Equal($"start:{startId}", await db.AdminQuerySingleAsync<string>(
                    "SELECT source_key FROM integrations.incidents"));
                break;
            }
            case "resume_failed":
            {
                var taskId = Guid.NewGuid();
                await db.AdminExecuteAsync($"""
                    INSERT INTO workflows.human_tasks
                        (id, application_id, name, state, workflow_instance_id, activity_instance_id, revision)
                    VALUES ('{taskId}', '{appId}', 'Missing instance', 'Completed', '{workflowInstanceId}', 'a', 2);
                    INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome)
                    VALUES ('{appId}', '{taskId}', 'Accept');
                    """);
                await using var provider = ResumeProvider();
                var processor = new WorkflowResumeProcessor(
                    SharedTablesFixture.ConnectionStringFor("workflows"), provider);
                var state = "";
                for (var pass = 0; pass < 4; pass++)
                {
                    await processor.ReconcileAsync();
                    state = await db.AdminQuerySingleAsync<string>(
                        $"SELECT state || ':' || failed_attempts FROM workflows.resume_outbox WHERE human_task_id = '{taskId}'");
                }
                Assert.True(state == "Incident:3", $"Resume outbox was {state}.");
                Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
                    "SELECT count(*) FROM integrations.incidents WHERE kind = 'resume_failed'"));
                Assert.Equal($"resume:{taskId}", await db.AdminQuerySingleAsync<string>(
                    "SELECT source_key FROM integrations.incidents"));
                break;
            }
        }
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM integrations.incidents WHERE application_id = '{appId}'"));
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("cancel")]
    [InlineData("resolve")]
    public async Task Actions_require_reason_and_audit(string action)
    {
        await db.ResetDataAsync();
        var (app, slug) = await SeedApiApplicationAsync();
        var incidentId = Guid.NewGuid();
        var instanceId = Guid.NewGuid().ToString();
        await SeedIncidentAsync(app.Id, incidentId, "data_operation",
            $"data_operation:{instanceId}:activity-1:invoices.create", Guid.Parse(instanceId), "activity-1",
            "invoices.create");
        await SeedWorkflowInstanceAsync(app.Id, instanceId);

        using var client = await api.ClientAsync("admin");
        using (var empty = await client.PostAsJsonAsync(
                   $"/api/admin/applications/{slug}/incidents/{incidentId}/actions",
                   new { action, reason = "   " }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Equal("reason_required", JsonDocument.Parse(await empty.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM integrations.incident_actions"));

        using var response = await client.PostAsJsonAsync(
            $"/api/admin/applications/{slug}/incidents/{incidentId}/actions",
            new { action, reason = "  Customer checked  " });
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(incidentId, body.GetProperty("incidentId").GetGuid());
        var expectedState = action == "retry" ? "open" : "closed";
        Assert.Equal(expectedState, body.GetProperty("state").GetString());

        // Each action writes one action row and one incident.<action> audit row.
        var actionRow = await db.AdminQueryAsync(
            $"""
            SELECT action, reason, actor_id FROM integrations.incident_actions
            WHERE incident_id = '{incidentId}'
            """,
            reader => (Action: reader.GetString(0), Reason: reader.GetString(1), Actor: reader.GetGuid(2)));
        var row = Assert.Single(actionRow);
        Assert.Equal(action, row.Action);
        Assert.Equal("Customer checked", row.Reason);
        Assert.Equal(Admin, row.Actor);

        var audit = await db.AdminQueryAsync(
            $"""
            SELECT event_type, actor, details->>'reason', details->>'incidentId'
            FROM audit.audit_records
            WHERE event_type = 'incident.{action}' AND details->>'incidentId' = '{incidentId}'
            """,
            reader => (Event: reader.GetString(0), Actor: reader.GetString(1),
                Reason: reader.GetString(2), Incident: reader.GetString(3)));
        var audited = Assert.Single(audit);
        Assert.Equal($"incident.{action}", audited.Event);
        Assert.Equal(Admin.ToString(), audited.Actor);
        Assert.Equal("Customer checked", audited.Reason);
        Assert.Equal(incidentId.ToString(), audited.Incident);

        if (action == "cancel")
        {
            // #74's cancel path wrote the workflow.instance.cancelled audit and request.
            Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
                $"SELECT count(*) FROM workflows.instance_cancel_requests WHERE instance_id = '{instanceId}'"));
            Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
                $"SELECT count(*) FROM audit.audit_records WHERE event_type = 'workflow.instance.cancelled' AND details->>'instanceId' = '{instanceId}'"));
        }
    }

    [Fact]
    public async Task A_closed_incident_refuses_a_second_action()
    {
        await db.ResetDataAsync();
        var (app, slug) = await SeedApiApplicationAsync();
        var incidentId = Guid.NewGuid();
        await SeedIncidentAsync(app.Id, incidentId, "data_operation",
            $"data_operation:{Guid.NewGuid()}:activity-1:invoices.create", Guid.NewGuid(), "activity-1",
            "invoices.create");
        using var client = await api.ClientAsync("admin");
        using (var first = await client.PostAsJsonAsync(
                   $"/api/admin/applications/{slug}/incidents/{incidentId}/actions",
                   new { action = "resolve", reason = "checked" }))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await client.PostAsJsonAsync(
            $"/api/admin/applications/{slug}/incidents/{incidentId}/actions",
            new { action = "retry", reason = "again" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("incident_closed", JsonDocument.Parse(await second.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM integrations.incident_actions WHERE incident_id = '{incidentId}'"));
    }

    [Fact]
    public async Task View_permission()
    {
        await db.ResetDataAsync();
        var (app, slug) = await SeedApiApplicationAsync();
        var incidentId = Guid.NewGuid();
        await SeedIncidentAsync(app.Id, incidentId, "data_operation",
            $"data_operation:{Guid.NewGuid()}:activity-1:invoices.create", Guid.NewGuid(), "activity-1",
            "invoices.create");

        var access = api.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(app.Id, IncidentApiFixture.HandlerUserId, false, false);
        await access.DefineRoleAsync(app.Id, "incident-handler");
        await access.GrantPermissionAsync(app.Id, "incident-handler", "handle", "incident");
        await access.GrantRoleToUserAsync(app.Id, "incident-handler", IncidentApiFixture.HandlerUserId);
        await access.GrantMembershipAsync(app.Id, IncidentApiFixture.OutsiderUserId, false, false);

        // Admin and the chosen Application Role can list and act.
        foreach (var role in new[] { "admin", "handler" })
        {
            using var client = await api.ClientAsync(role);
            using var list = await client.GetAsync($"/api/admin/applications/{slug}/incidents");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Single(JsonDocument.Parse(await list.Content.ReadAsStringAsync())
                .RootElement.GetProperty("items").EnumerateArray());
        }

        // A member without handle incident is refused with 403 forbidden.
        using var outsider = await api.ClientAsync("outsider");
        using (var denied = await outsider.GetAsync($"/api/admin/applications/{slug}/incidents"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("forbidden", JsonDocument.Parse(await denied.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }

        // An unknown slug is 404 unknown_application for an authorised caller.
        using (var unknown = await outsider.GetAsync(
                   $"/api/admin/applications/does-not-exist/incidents"))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // Anonymous callers get 401 before any lookup.
        using (var anonymous = api.Factory.CreateClient(new WebApplicationFactoryClientOptions
               {
                   BaseAddress = new Uri("https://egx.test"),
               }))
        using (var unauthorized = await anonymous.GetAsync($"/api/admin/applications/{slug}/incidents"))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        // CSRF is required on the cookie POST route.
        using (var handler = await api.ClientAsync("handler", csrf: false))
        using (var noCsrf = await handler.PostAsJsonAsync(
                   $"/api/admin/applications/{slug}/incidents/{incidentId}/actions",
                   new { action = "retry", reason = "checked" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
            Assert.Equal("csrf_required", JsonDocument.Parse(await noCsrf.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM integrations.incident_actions"));
        using (var handler = await api.ClientAsync("handler"))
        using (var allowed = await handler.PostAsJsonAsync(
                   $"/api/admin/applications/{slug}/incidents/{incidentId}/actions",
                   new { action = "retry", reason = "checked" }))
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task List_oldest_first_paged()
    {
        await db.ResetDataAsync();
        var (app, slug) = await SeedApiApplicationAsync();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var openedAt = new[]
        {
            "2026-12-11T09:00:00Z",
            "2026-12-11T09:10:00Z",
            "2026-12-11T09:20:00Z",
        };
        for (var index = 0; index < ids.Length; index++)
            await db.AdminExecuteAsync(
                $"INSERT INTO integrations.incidents (id, application_id, kind, source_key, opened_at, detail) " +
                $"VALUES ('{ids[index]}', '{app.Id}', 'data_operation', " +
                $"'data_operation:{app.Id}:a{index}:op{index}', '{openedAt[index]}', " +
                """'{"outcome":"outcome_uncertain","errorCode":"source_error"}'::jsonb)""");

        using var client = await api.ClientAsync("admin");
        using var first = await client.GetAsync(
            $"/api/admin/applications/{slug}/incidents?take=2");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(ids[..2], firstBody.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetGuid()).ToArray());
        Assert.Equal(ids[1], firstBody.GetProperty("nextAfter").GetGuid());

        using var second = await client.GetAsync(
            $"/api/admin/applications/{slug}/incidents?take=2&after={ids[1]}");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(ids[2], Assert.Single(secondBody.GetProperty("items").EnumerateArray())
            .GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, secondBody.GetProperty("nextAfter").ValueKind);

        using var tooLarge = await client.GetAsync(
            $"/api/admin/applications/{slug}/incidents?take=101");
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
    }

    [Fact]
    public async Task Incident_metrics_present()
    {
        await db.ResetDataAsync();
        IncidentMetrics.Ensure();
        var app = Guid.NewGuid();
        var incidents = IncidentsFor(db);
        var names = new HashSet<string>(StringComparer.Ordinal);
        long open = -1;
        double oldestAge = -1;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name != IncidentMetrics.MeterName) return;
            names.Add(instrument.Name);
            if (instrument.Name is IncidentMetrics.OpenGauge or IncidentMetrics.OldestAgeGauge)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == IncidentMetrics.OpenGauge && HasApplication(tags, app))
                Interlocked.Exchange(ref open, value);
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (instrument.Name == IncidentMetrics.OldestAgeGauge && HasApplication(tags, app))
                Interlocked.Exchange(ref oldestAge, value);
        });
        listener.Start();

        var firstId = await incidents.OpenAsync(app, Source("data_operation", "first", app));
        await db.AdminExecuteAsync(
            $"UPDATE integrations.incidents SET opened_at = now() - interval '10 seconds' WHERE id = '{firstId}'");
        await incidents.OpenAsync(app, Source("data_operation", "second", app));
        listener.RecordObservableInstruments();

        Assert.Contains(IncidentMetrics.OpenGauge, names);
        Assert.Contains(IncidentMetrics.OldestAgeGauge, names);
        Assert.Equal(2, open);
        Assert.InRange(oldestAge, 9.0, 11.0);

        // ActAsync refreshes the gauges too.
        var listed = await incidents.ListAsync(app, 10, null);
        await incidents.ActAsync(app, listed[0].Id, IncidentAction.Resolve, "checked", Admin);
        listener.RecordObservableInstruments();
        Assert.Equal(1, open);
    }

    private static bool HasApplication(ReadOnlySpan<KeyValuePair<string, object?>> tags, Guid app)
    {
        foreach (var tag in tags)
            if (tag.Key == "application" && tag.Value?.ToString() == app.ToString("D"))
                return true;
        return false;
    }

    private static IIncidents IncidentsFor(SharedTablesFixture _, TimeProvider? time = null) =>
        new Incidents(() => SharedTablesFixture.ConnectionStringFor("integrations"), time);

    private static IncidentSource Source(string kind, string key, Guid app, Guid? instance = null) =>
        new(kind, $"{kind}:{instance ?? app}:{key}", instance ?? app, "activity-1", null, 1,
            "outcome_uncertain", "source_error");

    private static DataOperation Operation(bool idempotent, bool readOnly = false) => new(
        "orders-write", DataOperationKind.Sql, "update orders set status = 'x' where id = :id",
        [new("id", "string")], [], ReadOnly: readOnly, Idempotent: idempotent, TimeoutSeconds: 30, MaxRows: 100);

    private static IReadOnlyDictionary<string, object?> Input() =>
        new Dictionary<string, object?> { ["id"] = "1" };

    private async Task<(ApplicationInfo App, string Slug)> SeedApiApplicationAsync()
    {
        var applications = api.Factory.Services.GetRequiredService<IApplications>();
        var app = (await applications.CreateAsync("inc-" + Guid.NewGuid().ToString("N")[..12],
            "Incidents API"))!;
        return (app, app.Slug);
    }

    private async Task SeedIncidentAsync(Guid applicationId, Guid incidentId, string kind, string sourceKey,
        Guid? workflowInstanceId, string? activityId, string? operationKey)
    {
        var workflowValue = workflowInstanceId is { } instance ? $"'{instance}'" : "NULL";
        var activityValue = activityId is null ? "NULL" : $"'{activityId}'";
        var operationValue = operationKey is null ? "NULL" : $"'{operationKey}'";
        await db.AdminExecuteAsync(
            $"INSERT INTO integrations.incidents " +
            $"(id, application_id, workflow_instance_id, activity_id, data_operation_key, kind, source_key, attempt, detail) " +
            $"VALUES ('{incidentId}', '{applicationId}', {workflowValue}, {activityValue}, {operationValue}, " +
            $"'{kind}', '{sourceKey}', 1, " +
            """'{"outcome":"outcome_uncertain","errorCode":"source_error"}'::jsonb)""");
    }

    private async Task SeedWorkflowInstanceAsync(Guid applicationId, string instanceId)
    {
        await db.AdminExecuteAsync($"""
            INSERT INTO workflows.workflow_instances
                (application_id, instance_id, definition_key, release_no, started_by, state, record_id)
            VALUES ('{applicationId}', '{instanceId}', 'flow', 1, 'test', 'Running', gen_random_uuid())
            """);
    }

    private static ServiceProvider ActivityProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddIntegrationsModule(_ => SharedTablesFixture.ConnectionStringFor("integrations"),
            _ => new InMemorySecretStore());
        services.AddRulesModule();
        services.AddElsa(elsa => elsa.AddPlatformActivities());
        return services.BuildServiceProvider();
    }

    private static async Task RunFaultingRuleAsync(ServiceProvider provider, Guid appId, int releaseNo)
    {
        var activity = new EvaluateRuleActivity
        {
            RuleKey = new Input<string>("broken"),
            DataJson = new Input<string>("{}"),
            ResultVariable = new Input<string>("result"),
        };
        var workflow = new Workflow(activity);
        workflow.Variables.Add(new Variable("ApplicationId", appId));
        workflow.Variables.Add(new Variable("ReleaseNo", releaseNo));
        var graph = await provider.GetRequiredService<IWorkflowGraphBuilder>().BuildAsync(workflow);
        var context = await provider.GetRequiredService<IActivityTestRunner>().RunAsync(graph, activity);
        Assert.Equal(ActivityStatus.Faulted, context.Status);
    }

    private static ServiceProvider StartProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddIntegrationsModule(_ => SharedTablesFixture.ConnectionStringFor("integrations"),
            _ => new InMemorySecretStore());
        return services.BuildServiceProvider();
    }

    private static ServiceProvider ResumeProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(_ => { });
            elsa.UseWorkflowRuntime(_ => { });
            elsa.AddPlatformActivities();
        });
        services.AddIntegrationsModule(_ => SharedTablesFixture.ConnectionStringFor("integrations"),
            _ => new InMemorySecretStore());
        return services.BuildServiceProvider();
    }
}

public sealed class IncidentConnector : IDataSourceConnector
{
    public int Calls { get; set; }
    public OperationOutcome Outcome { get; set; } = OperationOutcome.Ok;
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; set; } = [];

    public Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        Calls++;
        if (Outcome == OperationOutcome.Ok) return Task.FromResult(OperationResult.Ok(Rows));
        return Task.FromResult(new OperationResult(Outcome, Rows, ErrorCode, Message));
    }
}

public sealed class IncidentApiFixture : IAsyncLifetime
{
    public static readonly Guid AdminUserId = Guid.Parse("95959595-0000-0000-0000-000000000001");
    public static readonly Guid HandlerUserId = Guid.Parse("95959595-0000-0000-0000-000000000002");
    public static readonly Guid OutsiderUserId = Guid.Parse("95959595-0000-0000-0000-000000000003");

    public RecordingConnector Connector { get; } = new();
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Factory = new IncidentApiFactory(Connector);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await Factory.DisposeAsync();

    public async Task<HttpClient> ClientAsync(string role, bool csrf = true)
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://egx.test"),
        });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        if (csrf)
        {
            var response = await client.GetAsync("/bff/csrf");
            response.EnsureSuccessStatusCode();
            var token = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
                .RootElement.GetProperty("token").GetString();
            client.DefaultRequestHeaders.Add("X-CSRF-Token", token);
        }
        return client;
    }

    private sealed class IncidentApiFactory(RecordingConnector connector) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = "http://127.0.0.1:9/realms/test",
                    ["Auth:ClientId"] = "test",
                    ["Auth:ClientSecret"] = "test",
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["Platform:Domain"] = "egx.test",
                    ["Platform:StudioUrl"] = "",
                    ["Platform:RuntimeAudience"] = "egx-api",
                    ["Platform:InternalClient:ClientSecret"] = "test-internal",
                    ["Access:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("access"),
                    ["Applications:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("applications"),
                    ["Applications:AppConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Records:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("records"),
                    ["Workflows:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("workflows"),
                    ["Audit:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("audit"),
                    ["Audit:ReaderConnectionString"] = AuditFixture.ReaderConnectionString,
                    ["Endpoints:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("app"),
                    ["Integrations:ConnectionString"] = ModuleSchemaFixture.ConnectionStringFor("integrations"),
                    ["Integrations:OpenBao:Url"] = "http://127.0.0.1:9",
                    ["Integrations:OpenBao:Token"] = "test",
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<AuthenticationOptions>(options =>
                    options.SchemeMap[CookieAuthenticationDefaults.AuthenticationScheme].HandlerType =
                        typeof(IncidentTestAuthHandler));
                services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Sql, (_, _) => connector);
            });
        }
    }
}

internal sealed class IncidentTestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var role = Request.Headers["X-Test-Role"].ToString();
        if (string.IsNullOrEmpty(role)) return Task.FromResult(AuthenticateResult.NoResult());
        var (userId, name, admin) = role switch
        {
            "admin" => (IncidentApiFixture.AdminUserId, "admin", true),
            "handler" => (IncidentApiFixture.HandlerUserId, "handler", false),
            "outsider" => (IncidentApiFixture.OutsiderUserId, "outsider", false),
            _ => (Guid.Empty, "unknown", false),
        };
        var claims = new List<Claim>
        {
            new("sub", userId.ToString()),
            new("preferred_username", name),
        };
        if (admin) claims.Add(new Claim("groups", DesignTimeAuthorization.AdminGroup));
        var ticket = new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
