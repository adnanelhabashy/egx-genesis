using System.Reflection;
using NetArchTest.Rules;

namespace EgxGenesis.Architecture.Tests;

// The ADR-0001 module seams, enforced mechanically. Rule functions take the assembly set
// and root namespace so the negative-control tests can run them against fake modules.
internal static class ModuleRules
{
    // A module's .Internal namespace is off-limits to every other module; only the public
    // interface of a module may be referenced across the seam.
    public static IReadOnlyList<string> InternalLeaks(
        Assembly assembly, string rootNamespace, IReadOnlyList<string> modules)
    {
        var leaks = new List<string>();
        foreach (var module in modules)
        {
            var foreignInternals = modules
                .Where(other => other != module)
                .Select(other => $"{rootNamespace}.{other}.Internal")
                .ToArray();
            var result = Types.InAssembly(assembly)
                .That().ResideInNamespaceStartingWith($"{rootNamespace}.{module}")
                .ShouldNot().HaveDependencyOnAny(foreignInternals)
                .GetResult();
            AddFailingTypes(leaks, module, result.FailingTypes);
        }
        return leaks;
    }

    // Proxy for "touches Business Records" (ADR-0001): the database driver is allowed only in
    // the allowlist of modules that own tables — Records (Business Records), Access (the BFF's
    // server-side session store, issue #57, and Membership, issue #59), Audit (the
    // tamper-evident audit trail, issue #58), Applications (the Application registry,
    // issue #59), Workflows (Human Tasks, issue #66), Integrations (Data Sources and
    // Secret References, issue #246) and Endpoints (Idempotency, issue #87). The database-level
    // half is the per-module schema grants
    // (docker/postgres/bootstrap.sql, ModuleSchemaGrantTests), which keep every module
    // out of the other modules' schemas entirely.
    public static IReadOnlyList<string> BusinessTableLeaks(
        Assembly assembly, string rootNamespace, IReadOnlyList<string> modules)
    {
        var leaks = new List<string>();
        foreach (var module in modules.Where(m => m is not ("Records" or "Access" or "Audit" or "Applications" or "Workflows" or "Integrations" or "Endpoints")))
        {
            var result = Types.InAssembly(assembly)
                .That().ResideInNamespaceStartingWith($"{rootNamespace}.{module}")
                .ShouldNot().HaveDependencyOnAny("Npgsql")
                .GetResult();
            AddFailingTypes(leaks, module, result.FailingTypes);
        }
        return leaks;
    }

    private static void AddFailingTypes(List<string> leaks, string module, IEnumerable<Type>? failingTypes)
    {
        if (failingTypes is not null)
        {
            leaks.AddRange(failingTypes.Select(type => $"{module}: {type.FullName}"));
        }
    }
}
