using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using EgxGenesis.Worker;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Runtime.Options;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Models;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#178: the BFF (a real Keycloak login) plus an in-process Elsa worker host against
/// the same database, so a start's Reserved row is claimed and turned into a real Workflow
/// Instance by the production start module.</summary>
public sealed class EntryPointStartFixture : IAsyncLifetime
{
    public const string Entity = "Disclosure";
    public const string FormKey = "disclosure";
    public const string EntryPointKey = "disclosure";
    public const string SealedEntryPointKey = "sealed";
    public const string ReviewEntryPointKey = "review";

    public BffLoginFixture Bff { get; } = new();
    /// <summary>A started worker host: its own Elsa engine and Quartz scheduler. Its start poll
    /// and sweep are off, so a test that claims a start is the only claimer (#486).</summary>
    public WebApplication Worker { get; private set; } = null!;
    public ApplicationInfo Application { get; private set; } = null!;
    public Guid ActorId { get; private set; }
    public Guid SecondActorId { get; private set; }
    /// <summary>The Elsa Definitions the Entry Points name, published into the tenant and
    /// pinned by each Release, as the Studio's Publish path pins them.</summary>
    public string WorkflowKey { get; private set; } = "";
    public string SealedWorkflowKey { get; private set; } = "";
    /// <summary>A Workflow that opens a Human Task assigned to the Clerk, so the test can
    /// prove the resume reaches the instance in the Application's Elsa tenant (#178).</summary>
    public string ReviewWorkflowKey { get; private set; } = "";
    public IReadOnlyList<WorkflowReleasePin> WorkflowPins { get; private set; } = [];

    public async Task InitializeAsync()
    {
        await Bff.InitializeAsync();
        await MigrateWorkflowsAsync();
        Worker = BuildWorker();
        await Worker.StartAsync();
    }

    public async Task DisposeAsync()
    {
        // Quartz waits up to a minute for running jobs by default; the test host has none.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Worker.StopAsync(stop.Token);
        await Worker.DisposeAsync();
        await Bff.DisposeAsync();
        // The in-process engine and the BFF pool their connections per connection string for
        // the process lifetime; release them so the rest of the shared-database suite keeps
        // its headroom (100 slots for every agent on this machine).
        NpgsqlConnection.ClearAllPools();
    }

    public IEntryPointStarts Starts => Worker.Services.GetRequiredService<IEntryPointStarts>();
    public IWorkflowStartProcessor Processor => Worker.Services.GetRequiredService<IWorkflowStartProcessor>();
    public IApplications Applications => Bff.Factory.Services.GetRequiredService<IApplications>();

    /// <summary>A clean slate and the seeded active Release, per test.</summary>
    public async Task ResetAsync()
    {
        await new SharedTablesFixture().ResetDataAsync();
        ActorId = await Bff.Realm.GetUserIdAsync(KeycloakRealm.Username);
        SecondActorId = await Bff.Realm.CreateUserAsync(
            $"entry-point-{Guid.NewGuid():N}"[..24], "Second User");
        Application = (await Applications.ListAsync()).Single(application => application.Slug == "hr");
        await SeedAsync();
    }

    /// <summary>Releases the Entry Points of the active Release: two the Clerk may start
    /// (one opens a Human Task), and one whose Workflow permission the Clerk does not hold.</summary>
    public async Task SeedAsync()
    {
        // A real Elsa Definition Version in the Application's tenant, published the way the
        // Studio publishes one. The Entry Point names it, and the Release pins nothing for
        // it, so the start resolves the published Definition (the worker's pattern).
        var startPin = await PublishWorkflowAsync(Application.Id);
        var sealedPin = await PublishWorkflowAsync(Application.Id);
        var reviewPin = await PublishWorkflowAsync(Application.Id, new Sequence
        {
            Activities =
            {
                new HumanTaskActivity
                {
                    TaskName = new Input<string>("Review the disclosure"),
                    AssigneeId = new Input<Guid>(ActorId),
                    FormKey = new Input<string>(FormKey),
                    AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
                },
            },
        });
        WorkflowKey = startPin.DefinitionId;
        SealedWorkflowKey = sealedPin.DefinitionId;
        ReviewWorkflowKey = reviewPin.DefinitionId;
        WorkflowPins = [startPin, sealedPin, reviewPin];
        await SaveDraftAsync(DefinitionKind.DataModel, Entity, Model);
        await SaveDraftAsync(DefinitionKind.Form, FormKey, Form);
        await SaveDraftAsync(DefinitionKind.EntryPoint, EntryPointKey,
            $$"""{"formKey":"{{FormKey}}","workflowKey":"{{WorkflowKey}}","recordEntity":"{{Entity}}"}""");
        await SaveDraftAsync(DefinitionKind.EntryPoint, SealedEntryPointKey,
            $$"""{"formKey":"{{FormKey}}","workflowKey":"{{SealedWorkflowKey}}","recordEntity":"{{Entity}}"}""");
        await SaveDraftAsync(DefinitionKind.EntryPoint, ReviewEntryPointKey,
            $$"""{"formKey":"{{FormKey}}","workflowKey":"{{ReviewWorkflowKey}}","recordEntity":"{{Entity}}"}""");
        await SaveDraftAsync(DefinitionKind.RolePermissions, "clerk", Roles());
        var drafts = await Applications.GetChangedDraftsAsync(Application.Id);
        Assert.NotNull(await Applications.PublishAsync(Application.Id, ActorId, "test", drafts, WorkflowPins));

        var access = Bff.Factory.Services.GetRequiredService<IAccess>();
        foreach (var actor in new[] { ActorId, SecondActorId })
        {
            await access.GrantMembershipAsync(Application.Id, actor, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(Application.Id, "clerk", actor);
        }
    }

    /// <summary>Publishes the next Release of the same Definitions (the Rollback test).</summary>
    public async Task<int> PublishNextAsync(params (DefinitionKind Kind, string Key, string Content, int Revision)[] drafts)
    {
        foreach (var draft in drafts)
            await SaveDraftAsync(draft.Kind, draft.Key, draft.Content, draft.Revision);
        var changed = await Applications.GetChangedDraftsAsync(Application.Id);
        var release = await Applications.PublishAsync(Application.Id, ActorId, "test", changed, WorkflowPins);
        Assert.NotNull(release);
        return release!.Value;
    }

    public Task SaveDraftAsync(DefinitionKind kind, string key, string content, int revision = 0) =>
        Applications.SaveDraftAsync(Application.Id, ActorId, kind, key, content, revision);

    public Task<int> ActiveReleaseNoAsync() => ScalarAsync<int>(
        "SELECT active_release FROM applications.applications WHERE id = $1", Application.Id);

    /// <summary>Instances of the module's Elsa tenant with the given CorrelationId.</summary>
    public async Task<IReadOnlyList<(string Id, string CorrelationId, string State)>> InstancesAsync(
        string correlationId) => await AdminQueryAsync(
        """
        SELECT "Id", "CorrelationId", "SubStatus" FROM "Elsa"."WorkflowInstances" WHERE "CorrelationId" = $1
        """, reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2)), correlationId);

    public Task<string?> StartInstanceIdAsync(Guid startId) => ScalarAsync<string?>(
        "SELECT instance_id FROM workflows.workflow_starts WHERE start_id = $1", startId);

    public async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? default! : (T)result!;
    }

    public async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<T>> AdminQueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read,
        params object[] args)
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

    /// <summary>Publishes a Workflow Definition into the Application's Elsa tenant and
    /// returns its pin, the way the Studio publishes a Workflow.</summary>
    public async Task<WorkflowReleasePin> PublishWorkflowAsync(Guid applicationId, Activity? root = null)
    {
        await using var tenant = Worker.Services.GetRequiredService<ITenantScopeFactory>().CreateScope(new Tenant
        {
            Id = applicationId.ToString(),
            Name = applicationId.ToString(),
        });
        var publisher = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
        var draft = await publisher.NewAsync(root ?? new Sequence());
        var published = await publisher.PublishAsync(draft);
        Assert.True(published.Succeeded, string.Join("; ", published.ValidationErrors.Select(e => e.Message)));
        var definition = await tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>()
            .FindAsync(new WorkflowDefinitionFilter
            {
                DefinitionId = draft.DefinitionId,
                VersionOptions = VersionOptions.Published,
            }) ?? throw new InvalidOperationException($"Workflow \"{draft.DefinitionId}\" was not published.");
        return new WorkflowReleasePin(definition.DefinitionId, definition.Version, definition.Id);
    }

    private static async Task MigrateWorkflowsAsync()
    {
        await WorkerHost.MigrateWorkflowsAsync(
        [
            $"--Workflows:ConnectionString={PostgresTestSettings.AdminConnectionString}",
            "--Workflows:RuntimeRole=egx_workflows",
        ]);
    }

    private static WebApplication BuildWorker()
    {
        // A small pool: the in-process engine shares the development database with every
        // other suite, and Elsa opens one Npgsql pool per DbContext (5 * 3 contexts).
        static string Pooled(string module) => ModuleSchemaFixture.ConnectionStringFor(module) + ";Maximum Pool Size=5";
        return WorkerHost.Build(
        [
            $"--Workflows:ConnectionString={Pooled("workflows")}",
            $"--Applications:ConnectionString={Pooled("applications")}",
            $"--Applications:AppConnectionString={Pooled("app")}",
            $"--Access:ConnectionString={Pooled("access")}",
            $"--Records:ConnectionString={Pooled("records")}",
            $"--Audit:ConnectionString={Pooled("audit")}",
            "--Logging:LogLevel:Default=Warning",
        ], services =>
        {
            foreach (var background in services.Where(service =>
                         service.ImplementationType == typeof(EntryPointStartWorker)
                         || service.ImplementationType == typeof(EntryPointStartReconcileWorker)).ToArray())
                services.Remove(background);
        });
    }

    private const string Model =
        """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string"},{"name":"incidentDate","type":"date"},{"name":"occurredAt","type":"datetime"}]}""";

    private const string Form =
        """
        {"title":"Disclosure","name":"Disclosure","entity":"Disclosure","components":[
          {"type":"number","key":"amount","label":"Amount","validate":{"required":true}},
          {"type":"textfield","key":"reason","label":"Reason"},
          {"type":"day","key":"incidentDate","label":"Incident date"},
          {"type":"datetime","key":"occurredAt","label":"Occurred at"},
          {"type":"button","key":"submit","action":"submit","label":"Submit"}
        ]}
        """;

    // The Clerk starts both released Workflows, and creates and writes the record through
    // the Entry Points; the sealed Workflow has no grant.
    private string Roles() =>
        $$"""
        {"permissions":[
          {"action":"start","entity":"Workflow","field":"{{WorkflowKey}}"},
          {"action":"start","entity":"Workflow","field":"{{ReviewWorkflowKey}}"},
          {"action":"create","entity":"{{Entity}}","field":""},
          {"action":"write","entity":"{{Entity}}","field":"amount"},
          {"action":"write","entity":"{{Entity}}","field":"reason"},
          {"action":"write","entity":"{{Entity}}","field":"incidentDate"},
          {"action":"write","entity":"{{Entity}}","field":"occurredAt"}
        ]}
        """;
}

public sealed class NoopActivity : CodeActivity
{
    protected override ValueTask ExecuteAsync(ActivityExecutionContext context) => ValueTask.CompletedTask;
}

