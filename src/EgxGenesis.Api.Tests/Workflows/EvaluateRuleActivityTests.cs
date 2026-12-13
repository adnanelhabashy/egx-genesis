using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#72: an Evaluate Rule step reads the Rule at the Release the Instance pinned and
/// faults instead of storing a default when the Rule fails.</summary>
[Collection("Postgres")]
public sealed class EvaluateRuleActivityTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("72727272-0000-0000-0000-000000000001");
    private static readonly Guid Actor = Guid.Parse("72727272-0000-0000-0000-0000000000a0");
    private const string RuleV1 = """{"lit":{"t":"string","v":"release-1"}}""";
    private const string RuleV2 = """{"lit":{"t":"string","v":"release-2"}}""";
    private const string StatusRule =
        """{"op":"eq","args":[{"field":"status"},{"lit":{"t":"string","v":"open"}}]}""";

    private readonly SharedTablesFixture db;
    private readonly IApplications applications;
    private readonly IRecords records;

    public EvaluateRuleActivityTests(SharedTablesFixture db)
    {
        this.db = db;
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        // Publish materialises RolePermissions as egx_access inside the egx_app transaction (ADR-0053).
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        var provider = services.BuildServiceProvider();
        applications = provider.GetRequiredService<IApplications>();
        records = provider.GetRequiredService<IRecords>();
    }

    [Fact]
    public async Task Rule_is_evaluated_from_the_pinned_release()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync();

        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Rule, "which-release", RuleV1, 0);
        var release1 = await PublishAsync();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Rule, "which-release", RuleV2, 1);
        Assert.Equal(2, await PublishAsync());

        var (activity, context) = await RunActivityAsync(release1!.Value, "which-release", "{}");

        var result = context.Get(activity.Result)!;
        Assert.Equal("release-1", JsonNode.Parse(result)!["v"]!.GetValue<string>());
        Assert.Equal(result, context.GetVariable<object>("result"));
    }

    [Fact]
    public async Task Failing_rule_faults()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Rule, "broken",
            """{"op":"nope","args":[]}""", 0);
        var release = await PublishAsync();

        var result = await RunAsync(release!.Value, "broken", "{}");

        Assert.Equal(WorkflowSubStatus.Faulted, result.WorkflowState.SubStatus);
        Assert.Contains(result.WorkflowState.Incidents,
            incident => incident.Message.Contains("unknown op: nope", StringComparison.Ordinal));
        // No Result output and no result variable default: the Activity faulted before storing.
        Assert.False(result.WorkflowState.Output.ContainsKey("Result"));

        var (activity, context) = await RunActivityAsync(release.Value, "broken", "{}");
        Assert.Equal(ActivityStatus.Faulted, context.Status);
        Assert.Equal("missing_function", context.Get(activity.ErrorCode));
        Assert.Null(context.GetVariable<object>("result"));
    }

    [Fact]
    public async Task Unknown_key_fails_publish()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Rule, "status-rule", StatusRule, 0);
        Assert.Equal(1, await PublishAsync());

        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake", WorkflowDraft, 0);

        var error = await Assert.ThrowsAsync<DefinitionValidationException>(PublishAsync);

        Assert.Equal(DefinitionKind.Workflow, error.Kind);
        Assert.Equal("intake", error.Key);
        Assert.Contains(error.Errors, message => message == """
            Data key "extra" is not a field Rule "status-rule" reads.
            """);
        Assert.Contains(error.Errors, message => message == """
            RuleKey "missing-rule" is not a Rule Definition in this Release.
            """);
        Assert.Contains(error.Errors, message => message == "ResultVariable is required.");
        Assert.Equal(1, await applications.GetActiveReleaseNoAsync(App));
    }

    private async Task<int?> PublishAsync()
    {
        var drafts = await applications.GetChangedDraftsAsync(App);
        DefinitionValidator.ThrowIfInvalid(
            await DefinitionValidator.ValidateAsync(App, drafts, records, applications));
        return await applications.PublishAsync(App, Actor, "test", drafts, []);
    }

    private async Task SeedApplicationAsync() =>
        await db.AdminQuerySingleAsync<Guid>(
            """
            INSERT INTO applications.applications (id, slug, name)
            VALUES ('72727272-0000-0000-0000-000000000001', 'evaluate-rule', 'Evaluate Rule')
            ON CONFLICT (id) DO UPDATE SET active_release = NULL
            RETURNING id
            """);

    // An instance pinned to Release 1 puts ApplicationId/ReleaseNo on the Workflow. The
    // ActivityTestRunner awaits the single Activity, so its outputs are readable here.
    private static async Task<(EvaluateRuleActivity Activity, ActivityExecutionContext Context)> RunActivityAsync(
        int releaseNo, string ruleKey, string dataJson)
    {
        await using var provider = Provider();
        var activity = new EvaluateRuleActivity
        {
            RuleKey = new Input<string>(ruleKey),
            DataJson = new Input<string>(dataJson),
            ResultVariable = new Input<string>("result"),
        };
        var workflow = new Workflow(activity);
        workflow.Variables.Add(new Variable("ApplicationId", App));
        workflow.Variables.Add(new Variable("ReleaseNo", releaseNo));
        var graph = await provider.GetRequiredService<IWorkflowGraphBuilder>().BuildAsync(workflow);
        var context = await provider.GetRequiredService<IActivityTestRunner>().RunAsync(graph, activity);
        return (activity, context);
    }

    private static async Task<RunWorkflowResult> RunAsync(int releaseNo, string ruleKey, string dataJson)
    {
        await using var provider = Provider();
        var activity = new EvaluateRuleActivity
        {
            RuleKey = new Input<string>(ruleKey),
            DataJson = new Input<string>(dataJson),
            ResultVariable = new Input<string>("result"),
        };
        var workflow = new Workflow(activity);
        workflow.Variables.Add(new Variable("ApplicationId", App));
        workflow.Variables.Add(new Variable("ReleaseNo", releaseNo));
        return await provider.GetRequiredService<IWorkflowRunner>().RunAsync(workflow);
    }

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        // Publish materialises RolePermissions as egx_access inside the egx_app transaction (ADR-0053).
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddRulesModule();
        services.AddElsa(elsa => elsa.AddPlatformActivities());
        return services.BuildServiceProvider();
    }

    // Two faults in one Activity plus a third in another: one message per fault.
    private const string WorkflowDraft =
        """
        {"root":{"type":"Elsa.Flowchart","activities":[
          {"type":"EgxGenesis.Modules.Workflows.EvaluateRuleActivity","id":"evaluate-1",
           "ruleKey":{"typeName":"String","expression":{"type":"Literal","value":"status-rule"}},
           "dataJson":{"typeName":"String","expression":{"type":"Literal",
             "value":"{\"status\":{\"t\":\"string\",\"v\":\"open\"},\"extra\":{\"t\":\"string\",\"v\":\"x\"}}"}},
           "resultVariable":{"typeName":"String","expression":{"type":"Literal","value":"allowed"}}},
          {"type":"EgxGenesis.Modules.Workflows.EvaluateRuleActivity","id":"evaluate-2",
           "ruleKey":{"typeName":"String","expression":{"type":"Literal","value":"missing-rule"}},
           "dataJson":{"typeName":"String","expression":{"type":"Literal","value":"{}"}}}]}}
        """;
}
