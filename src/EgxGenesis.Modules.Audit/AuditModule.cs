using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Audit;

// Audit & Outbox module. Indicative interface (ADR-0001); signatures are refined on
// the module's own ticket.
public interface IAudit
{
    Task Record(string auditEvent);
    Task Enqueue(string message);
}

internal sealed class AuditModule : IAudit
{
    public Task Record(string auditEvent) => throw new NotImplementedException();
    public Task Enqueue(string message) => throw new NotImplementedException();
}

public static class AuditModuleRegistration
{
    public static IServiceCollection AddAuditModule(this IServiceCollection services)
        => services.AddSingleton<IAudit, AuditModule>();
}
