using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Elsa.Common.Multitenancy;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// #95 with real Elsa: Resolve continues the suspended Run Data Operation instance,
/// Retry runs the Operation once more, and Cancel uses #74's cancel path.
/// </summary>
[Collection("Postgres")]
public sealed class IncidentWorkflowTests(SharedTablesFixture db, IncidentWorkflowFixture api)
    : IClassFixture<SharedTablesFixture>, IClassFixture<IncidentWorkflowFixture>
{
    private static readonly Guid Admin = IncidentApiFixture.AdminUserId;

    [Fact]
    public async Task Resolve_continues()
    {
        await db.ResetDataAsync();
        var app = await SeedAsync(idempotent: false);
        var connector = api.Connector;
        connector.Reset();
        connector.Respond = (_, _) => OperationResult.Timeout();

        var started = await StartWorkflowAsync(app);
        Assert.Equal(1, connector.Calls);
        var incident = await SingleIncidentAsync(app.Application.Id);
        Assert.Equal("open", incident.State);
        Assert.Equal("outcome_uncertain", incident.Detail);
        Assert.Equal("Suspended", await InstanceStatusAsync(started));

        using (var admin = await api.ClientAsync("admin"))
        using (var resolved = await admin.PostAsJsonAsync(
                   $"/api/admin/applications/{app.Application.Slug}/incidents/{incident.Id}/actions",
                   new { action = "resolve", reason = "Confirmed at the source" }))
        {
            Assert.True(resolved.StatusCode == HttpStatusCode.OK,
                await resolved.Content.ReadAsStringAsync());
            Assert.Equal("closed", JsonDocument.Parse(await resolved.Content.ReadAsStringAsync())
                .RootElement.GetProperty("state").GetString());
        }

        await RunResumePassAsync();
        Assert.Equal("Finished", await InstanceStatusAsync(started));
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task Retry_runs_once()
    {
        await db.ResetDataAsync();
        var app = await SeedAsync(idempotent: false);
        var connector = api.Connector;
        connector.Reset();
        connector.Respond = (_, _) => connector.Calls == 1
            ? OperationResult.Timeout()
            : OperationResult.Ok([]);

        var started = await StartWorkflowAsync(app);
        Assert.Equal(1, connector.Calls);
        var incident = await SingleIncidentAsync(app.Application.Id);

        using (var admin = await api.ClientAsync("admin"))
        using (var retried = await admin.PostAsJsonAsync(
                   $"/api/admin/applications/{app.Application.Slug}/incidents/{incident.Id}/actions",
                   new { action = "retry", reason = "Source is back up" }))
        {
            Assert.True(retried.StatusCode == HttpStatusCode.OK,
                await retried.Content.ReadAsStringAsync());
        }

        await RunResumePassAsync();
        Assert.Equal(2, connector.Calls);
        Assert.Equal("Finished", await InstanceStatusAsync(started));
    }

    [Fact]
    public async Task Pre_connector_failure_faults_and_opens_activity_incident()
    {
        await db.ResetDataAsync();
        var app = await SeedAsync(idempotent: false);
        var connector = api.Connector;
        connector.Reset();

        var started = await StartWorkflowAsync(app, "missing-operation");

        Assert.Equal(0, connector.Calls);
        Assert.Equal("Faulted", await InstanceStatusAsync(started));
        var incidents = await db.AdminQueryAsync(
            $"""
            SELECT kind, source_key, detail->>'outcome' FROM integrations.incidents
            WHERE application_id = '{app.Application.Id}'
            """,
            reader => (Kind: reader.GetString(0), SourceKey: reader.GetString(1), Outcome: reader.GetString(2)));
        var incident = Assert.Single(incidents);
        Assert.Equal("activity_faulted", incident.Kind);
        Assert.StartsWith("activity:", incident.SourceKey);
        Assert.Equal("activity_faulted", incident.Outcome);
    }

    [Fact]
    public async Task Cancel_applies_rule()
    {
        await db.ResetDataAsync();
        var app = await SeedAsync(idempotent: false);
        var instanceId = Guid.NewGuid().ToString("N");
        var incidentId = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $"INSERT INTO workflows.workflow_instances " +
            $"(application_id, instance_id, definition_key, release_no, started_by, state, record_id) " +
            $"VALUES ('{app.Application.Id}', '{instanceId}', 'flow', 1, 'test', 'Running', gen_random_uuid()); " +
            $"INSERT INTO workflows.human_tasks " +
            $"(id, application_id, name, state, workflow_instance_id, activity_id, activity_instance_id, revision) " +
            $"VALUES ('{Guid.NewGuid()}', '{app.Application.Id}', 'Review', 'Pending', " +
            $"'{instanceId}', 'activity-1', 'execution-1', 1); " +
            $"INSERT INTO integrations.incidents " +
            $"(id, application_id, workflow_instance_id, activity_id, data_operation_key, kind, source_key, detail) " +
            $"VALUES ('{incidentId}', '{app.Application.Id}', '{Guid.Parse(instanceId)}', " +
            $"'activity-1', 'invoices.create', 'data_operation', " +
            $"'data_operation:{instanceId}:activity-1:invoices.create', " +
            """'{"outcome":"outcome_uncertain","errorCode":"timeout"}'::jsonb)""");

        using var admin = await api.ClientAsync("admin");
        using var response = await admin.PostAsJsonAsync(
            $"/api/admin/applications/{app.Application.Slug}/incidents/{incidentId}/actions",
            new { action = "cancel", reason = "Duplicate submission" });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        Assert.Equal("closed", await db.AdminQuerySingleAsync<string>(
            $"SELECT state FROM integrations.incidents WHERE id = '{incidentId}'"));
        Assert.Equal("Pending:Duplicate submission", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || reason FROM workflows.instance_cancel_requests WHERE instance_id = '{instanceId}'"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'workflow.instance.cancelled' AND details->>'instanceId' = '{instanceId}'
            """));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
            SELECT count(*) FROM audit.audit_records
            WHERE event_type = 'incident.cancel' AND details->>'incidentId' = '{incidentId}'
            """));
    }

    private sealed record Seeded(ApplicationInfo Application, int ReleaseNo);

    private async Task<Seeded> SeedAsync(bool idempotent)
    {
        var applications = api.Factory.Services.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync(
            "wf-" + Guid.NewGuid().ToString("N")[..12], "Incident Workflow"))!;
        await db.AdminExecuteAsync(
            $"INSERT INTO integrations.data_sources " +
            $"(application_id, key, name, kind, mode, is_production, secret_reference, allowed_hosts, created_by) " +
            $"VALUES ('{application.Id}', 'orders-write', 'Orders', 'postgres', 'read_write', false, " +
            $"'bao://secret/data/applications/{application.Id}/orders-write', '{{}}', '{Admin}')");
        var content =
            $$"""
            {"dataSource":"orders-write","kind":"sql",
             "sql":"update orders set status = 'x' where id = :id",
             "inputs":[{"name":"id","type":"string"}],"outputs":[],
             "readOnly":false,"idempotent":{{(idempotent ? "true" : "false")}},"timeoutSeconds":30,"maxRows":100}
            """;
        await applications.SaveDraftAsync(application.Id, Admin, DefinitionKind.DataOperation,
            "orders-write", content, 0);
        var release = await applications.PublishAsync(application.Id, Admin, "test",
            await applications.GetChangedDraftsAsync(application.Id), []);
        return new Seeded(application, release!.Value);
    }

    private async Task<string> StartWorkflowAsync(Seeded seeded, string operationKey = "orders-write")
    {
        await using var tenant = api.Factory.Services.GetRequiredService<ITenantScopeFactory>()
            .CreateScope(new Tenant { Id = seeded.Application.Id.ToString(), Name = seeded.Application.Id.ToString() });
        var publisher = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
        var draft = await publisher.NewAsync(new Sequence
        {
            Activities =
            {
                new RunDataOperationActivity
                {
                    DataOperationKey = new Input<string>(operationKey),
                    Inputs = new Input<IDictionary<string, string>>(new Dictionary<string, string>()),
                },
            },
        });
        var published = await publisher.PublishAsync(draft);
        Assert.True(published.Succeeded, string.Join("; ", published.ValidationErrors.Select(error => error.Message)));
        var variables = new Dictionary<string, object>
        {
            ["ApplicationId"] = seeded.Application.Id.ToString(),
            ["ReleaseNo"] = seeded.ReleaseNo,
        };
        var runtime = tenant.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        var started = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(draft.DefinitionId,
                VersionOptions.Published),
            Input = variables,
            Variables = variables,
        });
        return started.WorkflowInstanceId;
    }

    private async Task RunResumePassAsync()
    {
        using var scope = api.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowResumeProcessor>().ReconcileAsync();
    }

    private async Task<string?> InstanceStatusAsync(string instanceId)
    {
        var status = await db.AdminQueryAsync(
            $"SELECT \"SubStatus\" FROM \"Elsa\".\"WorkflowInstances\" WHERE \"Id\" = '{instanceId}'",
            reader => reader.GetString(0));
        return status.SingleOrDefault();
    }

    private async Task<(Guid Id, string State, string Detail)> SingleIncidentAsync(Guid applicationId)
    {
        var rows = await db.AdminQueryAsync(
            $"""
            SELECT id, state, detail->>'outcome' FROM integrations.incidents
            WHERE application_id = '{applicationId}' AND kind = 'data_operation'
            """,
            reader => (reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        return Assert.Single(rows);
    }
}

public sealed class IncidentWorkflowFixture : IAsyncLifetime
{
    public RecordingConnector Connector { get; } = new();
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await WorkerHost.MigrateWorkflowsAsync(
        [
            $"--Workflows:ConnectionString={PostgresTestSettings.AdminConnectionString}",
            "--Workflows:RuntimeRole=egx_workflows",
        ]);
        NpgsqlConnection.ClearAllPools();
        Factory = new IncidentWorkflowApiFactory(Connector);
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }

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

    private sealed class IncidentWorkflowApiFactory(RecordingConnector connector) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            static string Pooled(string module) => ModuleSchemaFixture.ConnectionStringFor(module) + ";Maximum Pool Size=5";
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
                    ["Access:ConnectionString"] = Pooled("access"),
                    ["Applications:ConnectionString"] = Pooled("applications"),
                    ["Applications:AppConnectionString"] = Pooled("app"),
                    ["Records:ConnectionString"] = Pooled("records"),
                    ["Workflows:ConnectionString"] = Pooled("workflows"),
                    ["Audit:ConnectionString"] = Pooled("audit"),
                    ["Audit:ReaderConnectionString"] = AuditFixture.ReaderConnectionString,
                    ["Endpoints:ConnectionString"] = Pooled("app"),
                    ["Integrations:ConnectionString"] = Pooled("integrations"),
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
                services.AddWorkflowEngine(Pooled("workflows"));
                services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));
            });
        }
    }
}
