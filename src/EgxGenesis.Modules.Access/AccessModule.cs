using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Access;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IAccess
{
    bool Can(Guid actorId, string action, string resource);
    string ScopeFilter(Guid actorId, string entity);
}

internal sealed class AccessModule : IAccess
{
    public bool Can(Guid actorId, string action, string resource) => throw new NotImplementedException();
    public string ScopeFilter(Guid actorId, string entity) => throw new NotImplementedException();
}

public static class AccessModuleRegistration
{
    public static IServiceCollection AddAccessModule(this IServiceCollection services)
        => services.AddSingleton<IAccess, AccessModule>();
}
