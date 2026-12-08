using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Architecture.Tests;

public class ModuleSeamTests
{
    private const string RootNamespace = "EgxGenesis.Modules";

    private static readonly string[] Modules =
        ["Applications", "Access", "Records", "Workflows", "Rules", "Integrations", "Endpoints", "Audit"];

    private static readonly System.Reflection.Assembly[] ModuleAssemblies =
    [
        typeof(IApplications).Assembly,
        typeof(IAccess).Assembly,
        typeof(IRecords).Assembly,
        typeof(IWorkflows).Assembly,
        typeof(IRules).Assembly,
        typeof(IIntegrations).Assembly,
        typeof(IEndpoints).Assembly,
        typeof(IAudit).Assembly,
    ];

    [Fact]
    public void No_module_references_another_modules_internals()
    {
        var leaks = ModuleAssemblies
            .SelectMany(assembly => ModuleRules.InternalLeaks(assembly, RootNamespace, Modules))
            .ToList();

        Assert.Empty(leaks);
    }

    [Fact]
    public void Only_table_owning_modules_use_the_database_driver()
    {
        var leaks = ModuleAssemblies
            .SelectMany(assembly => ModuleRules.BusinessTableLeaks(assembly, RootNamespace, Modules))
            .ToList();

        Assert.Empty(leaks);
    }

    // Negative controls: the rules above must catch the violations they exist to catch.
    [Fact]
    public void Internal_rule_catches_a_cross_module_internal_reference()
    {
        var leaks = ModuleRules.InternalLeaks(
            typeof(ModuleSeamTests).Assembly, "EgxGenesis.FakeModules", ["Access", "Records"]);

        Assert.Contains(leaks, leak => leak.StartsWith("Access: EgxGenesis.FakeModules.Access.Cheats"));
    }

    [Fact]
    public void Database_rule_catches_a_non_records_module_using_the_driver()
    {
        var leaks = ModuleRules.BusinessTableLeaks(
            typeof(ModuleSeamTests).Assembly, "EgxGenesis.FakeModules", ["Endpoints", "Records"]);

        Assert.Contains(leaks, leak => leak.StartsWith("Endpoints: EgxGenesis.FakeModules.Endpoints.Cheats"));
    }
}
