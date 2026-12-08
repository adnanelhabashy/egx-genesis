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

    // Proxy for "touches Business Records" (ADR-0001): only Records may use the database
    // driver directly. The database-level half of the enforcement is the per-module schema
    // grants (docker/postgres/module-schemas.sql, ModuleSchemaGrantTests).
    // shortcut: forbids Npgsql outside Records entirely, but every module owns a schema;
    // when Audit (#58) or another module needs its own tables, narrow this to an allowlist
    // and rely on the schema grants to keep them out of Business Records.
    public static IReadOnlyList<string> BusinessTableLeaks(
        Assembly assembly, string rootNamespace, IReadOnlyList<string> modules)
    {
        var leaks = new List<string>();
        foreach (var module in modules.Where(m => m != "Records"))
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
