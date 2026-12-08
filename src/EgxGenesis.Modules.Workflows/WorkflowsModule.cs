using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Workflows;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IWorkflows
{
    Task<Guid> Start(string definitionId, Guid actorId);
    Task CompleteTask(Guid taskId, Guid actorId, string outcome);
    Task<IReadOnlyList<Guid>> Inbox(Guid actorId);
}

internal sealed class WorkflowsModule : IWorkflows
{
    public Task<Guid> Start(string definitionId, Guid actorId) => throw new NotImplementedException();
    public Task CompleteTask(Guid taskId, Guid actorId, string outcome) => throw new NotImplementedException();
    public Task<IReadOnlyList<Guid>> Inbox(Guid actorId) => throw new NotImplementedException();
}

public static class WorkflowsModuleRegistration
{
    public static IServiceCollection AddWorkflowsModule(this IServiceCollection services)
        => services.AddSingleton<IWorkflows, WorkflowsModule>();
}
