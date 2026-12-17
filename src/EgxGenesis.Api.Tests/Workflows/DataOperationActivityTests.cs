using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#93: the Run Data Operation Activity calls IIntegrations once, maps its outputs to
/// Workflow variables and never retries a non-idempotent operation.</summary>
[Collection("Postgres")]
public sealed class DataOperationActivityTests(SharedTablesFixture _) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid Actor = Guid.Parse("93939393-0000-0000-0000-0000000000a0");

    [Fact]
    public async Task Outputs_to_variables()
    {
        var integrations = new RecordingIntegrations
        {
            // The real RunAsync returns the pinned Definition's declared outputs; the fake
            // mirrors that contract for the same definition saved below.
            Respond = _ => new OperationResult(OperationOutcome.Ok,
            [
                new Dictionary<string, object?> { ["id"] = "a1", ["status"] = "open" },
            ], DeclaredOutputs: [new DataOperationOutput("orderId", "string", "id")]),
        };
        await using var provider = Provider(integrations);
        var applications = provider.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync("do-act-" + Guid.NewGuid().ToString("N")[..12],
            "Data Operation Activity"))!;
        const string key = "orders-read";
        await applications.SaveDraftAsync(application.Id, Actor, DefinitionKind.DataOperation, key,
            """
            {"dataSource":"orders-read","kind":"sql",
             "sql":"select id, status from orders where status = :status",
             "inputs":[{"name":"status","type":"string"}],
             "outputs":[{"name":"orderId","type":"string","column":"id"}],
             "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}
            """, 0);
        var releaseNo = await applications.PublishAsync(application.Id, Actor, "test",
            await applications.GetChangedDraftsAsync(application.Id), []);

        var (context, activity) = await RunActivityAsync(provider, application.Id, releaseNo!.Value, key,
            new Dictionary<string, string> { ["status"] = "statusVariable" },
            new Dictionary<string, object> { ["statusVariable"] = "open" });

        Assert.Equal(ActivityStatus.Completed, context.Status);
        Assert.Equal(1, integrations.Calls);
        Assert.Equal(application.Id, integrations.ApplicationId);
        Assert.Equal(key, integrations.Key);
        Assert.Equal(releaseNo, integrations.ReleaseNo);
        Assert.Equal("open", integrations.Input!["status"]);
        Assert.Equal("a1", context.GetVariable<object>("orderId"));
        var outputs = Assert.IsAssignableFrom<IDictionary<string, object?>>(context.Get(activity.Outputs));
        Assert.Equal("a1", outputs["orderId"]);
    }

    [Fact]
    public async Task No_retry_non_idempotent()
    {
        var integrations = new RecordingIntegrations
        {
            Respond = _ => OperationResult.Timeout() with { IncidentOpened = true },
        };
        await using var provider = Provider(integrations);
        var applications = provider.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync("do-retry-" + Guid.NewGuid().ToString("N")[..12],
            "Data Operation Retry"))!;
        const string key = "orders-write";
        await applications.SaveDraftAsync(application.Id, Actor, DefinitionKind.DataOperation, key,
            """
            {"dataSource":"orders-write","kind":"sql","sql":"select 1",
             "inputs":[],"outputs":[],"readOnly":false,"idempotent":false,
             "timeoutSeconds":30,"maxRows":100}
            """, 0);
        var releaseNo = await applications.PublishAsync(application.Id, Actor, "test",
            await applications.GetChangedDraftsAsync(application.Id), []);

        var (context, _) = await RunActivityAsync(provider, application.Id, releaseNo!.Value, key,
            new Dictionary<string, string>(), new Dictionary<string, object>());

        // #95: a failed Data Operation suspends on a bookmark for an operator action.
        Assert.NotEqual(ActivityStatus.Faulted, context.Status);
        Assert.Equal(1, integrations.Calls);
        Assert.NotNull(integrations.Incident);
        Assert.Equal(application.Id, integrations.Incident!.ApplicationId);
        Assert.Equal(key, integrations.Incident.OperationKey);
    }

    private static async Task<(ActivityExecutionContext Context, RunDataOperationActivity Activity)>
        RunActivityAsync(ServiceProvider provider, Guid applicationId, int releaseNo, string key,
            Dictionary<string, string> inputs, Dictionary<string, object> variables)
    {
        var activity = new RunDataOperationActivity
        {
            DataOperationKey = new Input<string>(key),
            Inputs = new Input<IDictionary<string, string>>(inputs),
        };
        var workflow = new Workflow(activity);
        workflow.Variables.Add(new Variable("ApplicationId", applicationId));
        workflow.Variables.Add(new Variable("ReleaseNo", releaseNo));
        foreach (var (name, value) in variables) workflow.Variables.Add(new Variable(name, value));
        var graph = await provider.GetRequiredService<IWorkflowGraphBuilder>().BuildAsync(workflow);
        var context = await provider.GetRequiredService<IActivityTestRunner>().RunAsync(graph, activity);
        return (context, activity);
    }

    private static ServiceProvider Provider(RecordingIntegrations integrations)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddSingleton<IIntegrations>(integrations);
        services.AddElsa(elsa => elsa.AddPlatformActivities());
        return services.BuildServiceProvider();
    }

    private sealed class RecordingIntegrations : IIntegrations
    {
        public Func<IReadOnlyDictionary<string, object?>, OperationResult> Respond { get; set; } =
            _ => OperationResult.Ok([]);
        public int Calls { get; private set; }
        public Guid ApplicationId { get; private set; }
        public string? Key { get; private set; }
        public int? ReleaseNo { get; private set; }
        public IReadOnlyDictionary<string, object?>? Input { get; private set; }

        public Task<OperationResult> RunAsync(Guid applicationId, string key,
            IReadOnlyDictionary<string, object?> input, Guid actorId, IReadOnlyCollection<string> groups,
            CancellationToken ct, int? releaseNo = null, OperationIncidentContext? incident = null)
        {
            Calls++;
            ApplicationId = applicationId;
            Key = key;
            ReleaseNo = releaseNo;
            Input = input;
            Incident = incident;
            return Task.FromResult(Respond(input));
        }

        public OperationIncidentContext? Incident { get; private set; }
    }
}
