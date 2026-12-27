using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Plugins;
using EgxGenesis.Rules;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

// Rule function Code Plugins (#237, ADR-0056): money-round ships both evaluator
// implementations and conformance cases; Publish accepts a plugin function only for
// an Application where the plugin is enabled.
[Collection("Postgres")]
public sealed class RuleFunctionPluginTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly JsonObject Corpus = JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "conformance-cases.json")))!.AsObject();

    static RuleFunctionPluginTests() => RuleFunctionAdapter.RegisterFunctions();

    private const string MoneyRoundForm = """
        {
          "display": "form",
          "components": [
            {"type": "number", "key": "amount"},
            {"type": "number", "key": "rounded"}
          ],
          "rules": [
            {
              "key": "round-amount",
              "kind": "calculation",
              "target": "rounded",
              "expression": {"op": "egx_money_round", "args": [{"field": "amount"}]},
              "tests": [
                {"name": "half even down", "data": {"amount": {"t": "decimal", "v": "2.345"}},
                 "expect": {"value": {"t": "decimal", "v": "2.34"}}}
              ]
            }
          ]
        }
        """;

    [Fact]
    public void Plugin_manifest_matches_adapter()
    {
        var manifest = JsonNode.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "plugin.json")))!.AsObject();

        Assert.Equal(RuleFunctionAdapter.MoneyRound.Id, manifest["id"]!.GetValue<string>());
        Assert.Equal(RuleFunctionAdapter.MoneyRound.Kind, manifest["kind"]!.GetValue<string>());
        Assert.Equal(RuleFunctionAdapter.MoneyRound.Function, manifest["function"]!.GetValue<string>());
        Assert.Equal(RuleFunctionAdapter.MoneyRound.Arity, manifest["arity"]!.GetValue<int>());
        Assert.Equal(RuleFunctionAdapter.MoneyRoundPlugin.Version, manifest["version"]!.GetValue<string>());
        Assert.Equal(RuleFunctionAdapter.MoneyRoundPlugin.Licence, manifest["licence"]!.GetValue<string>());
        Assert.Equal(RuleFunctionAdapter.MoneyRoundPlugin.MinimumPlatformVersion,
            manifest["minimumPlatformVersion"]!.GetValue<string>());
    }

    [Fact]
    public void Dotnet_and_typescript_agree()
    {
        RuleFunctionAdapter.RegisterFunctions();
        var cases = Corpus["cases"]!.AsArray()
            .Where(c => c!["rule"]?["op"]?.GetValue<string>() == "egx_money_round"
                && c["expect"]!["error"] is null).ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            var result = RuleEvaluator.Evaluate(c!["rule"]!, c["data"]!);
            Assert.True(result.Ok, c["name"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(RuleValues.Canonical(result.Value!)),
                c["expect"]!["value"]!), c["name"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Enabled_function_passes_publish()
    {
        await db.ResetDataAsync();
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var ruleFunctions = provider.GetRequiredService<RuleFunctionAdapter>();
        var appA = await CreateApplicationAsync(applications, "rule-a");
        var appB = await CreateApplicationAsync(applications, "rule-b");
        var actor = Guid.NewGuid();
        await applications.SetPluginEnabledAsync(appA.Id, actor, RuleFunctionAdapter.MoneyRound.Id, true);

        await applications.SaveDraftAsync(appA.Id, actor, DefinitionKind.Form, "main", MoneyRoundForm, 0);
        var draftsA = await applications.GetChangedDraftsAsync(appA.Id);
        var errorsA = await DefinitionValidator.ValidateAsync(appA.Id, draftsA, records, applications,
            ruleFunctions: ruleFunctions);
        Assert.Empty(errorsA);
        DefinitionValidator.ThrowIfInvalid(errorsA);
        Assert.Equal(1, await applications.PublishAsync(appA.Id, actor, "test", draftsA, []));

        // Enabling the plugin for App A does not let App B publish the same function.
        await applications.SaveDraftAsync(appB.Id, actor, DefinitionKind.Form, "main", MoneyRoundForm, 0);
        var error = await Assert.ThrowsAsync<DefinitionValidationException>(() =>
            PublishAsync(applications, records, ruleFunctions, appB.Id, actor));
        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Contains(error.Errors,
            message => message.Contains("op \"egx_money_round\" is not enabled for this Application"));
        Assert.Null(await applications.GetActiveReleaseNoAsync(appB.Id));
    }

    [Fact]
    public async Task Disabled_function_fails_publish()
    {
        await db.ResetDataAsync();
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var ruleFunctions = provider.GetRequiredService<RuleFunctionAdapter>();
        var application = await CreateApplicationAsync(applications, "rule-disabled");
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", MoneyRoundForm, 0);

        var error = await Assert.ThrowsAsync<DefinitionValidationException>(() =>
            PublishAsync(applications, records, ruleFunctions, application.Id, actor));

        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Equal("main", error.Key);
        Assert.Contains(error.Errors,
            message => message.Contains("op \"egx_money_round\" is not enabled for this Application"));
        Assert.Null(await applications.GetActiveReleaseNoAsync(application.Id));
    }

    [Fact]
    public async Task Unknown_function_fails_publish()
    {
        await db.ResetDataAsync();
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var ruleFunctions = provider.GetRequiredService<RuleFunctionAdapter>();
        var application = await CreateApplicationAsync(applications, "rule-unknown");
        var actor = Guid.NewGuid();
        await applications.SetPluginEnabledAsync(application.Id, actor, RuleFunctionAdapter.MoneyRound.Id, true);
        var unknown = MoneyRoundForm.Replace("egx_money_round", "egx_mystery");
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", unknown, 0);

        var error = await Assert.ThrowsAsync<DefinitionValidationException>(() =>
            PublishAsync(applications, records, ruleFunctions, application.Id, actor));

        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Contains(error.Errors, message => message.Contains("unknown op \"egx_mystery\""));
        Assert.Null(await applications.GetActiveReleaseNoAsync(application.Id));
    }

    private static async Task<int?> PublishAsync(IApplications applications, IRecords records,
        RuleFunctionAdapter ruleFunctions, Guid applicationId, Guid actor)
    {
        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(
            applicationId, drafts, records, applications, ruleFunctions: ruleFunctions));
        return await applications.PublishAsync(applicationId, actor, "test", drafts, []);
    }

    private static async Task<ApplicationInfo> CreateApplicationAsync(IApplications applications, string prefix)
    {
        var slug = prefix + "-" + Guid.NewGuid().ToString("N")[..8];
        return (await applications.CreateAsync(slug, prefix))!;
    }

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }
}
