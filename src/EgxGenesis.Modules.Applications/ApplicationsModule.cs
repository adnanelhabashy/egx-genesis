using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Applications;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IApplications
{
    Task SaveDraft(Guid applicationId, string draft);
    Task Publish(Guid applicationId);
    Task Rollback(Guid applicationId);
    Task<Guid?> ResolveActiveRelease(Guid applicationId);
}

internal sealed class ApplicationsModule : IApplications
{
    public Task SaveDraft(Guid applicationId, string draft) => throw new NotImplementedException();
    public Task Publish(Guid applicationId) => throw new NotImplementedException();
    public Task Rollback(Guid applicationId) => throw new NotImplementedException();
    public Task<Guid?> ResolveActiveRelease(Guid applicationId) => throw new NotImplementedException();
}

public static class ApplicationsModuleRegistration
{
    public static IServiceCollection AddApplicationsModule(this IServiceCollection services)
        => services.AddSingleton<IApplications, ApplicationsModule>();
}
