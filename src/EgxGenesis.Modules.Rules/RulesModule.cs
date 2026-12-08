using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Rules;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IRules
{
    bool Evaluate(string rule, string context);
}

internal sealed class RulesModule : IRules
{
    public bool Evaluate(string rule, string context) => throw new NotImplementedException();
}

public static class RulesModuleRegistration
{
    public static IServiceCollection AddRulesModule(this IServiceCollection services)
        => services.AddSingleton<IRules, RulesModule>();
}
