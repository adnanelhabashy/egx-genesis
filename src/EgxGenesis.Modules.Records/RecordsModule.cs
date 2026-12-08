using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Records;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
// Records is the only module allowed to touch Business Records (ADR-0001, ADR-0047).
public interface IRecords
{
    Task<string> Execute(string operation, Guid actorId, string input);
    Task<string> Query(string entity, Guid actorId, string query);
}

internal sealed class RecordsModule : IRecords
{
    public Task<string> Execute(string operation, Guid actorId, string input) => throw new NotImplementedException();
    public Task<string> Query(string entity, Guid actorId, string query) => throw new NotImplementedException();
}

public static class RecordsModuleRegistration
{
    public static IServiceCollection AddRecordsModule(this IServiceCollection services)
        => services.AddSingleton<IRecords, RecordsModule>();
}
