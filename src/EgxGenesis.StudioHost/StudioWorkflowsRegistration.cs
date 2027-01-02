using Elsa.Studio.Contracts;
using Elsa.Studio.Extensions;
using Elsa.Studio.Workflows.Domain.Contracts;
using Elsa.Studio.Workflows.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EgxGenesis.StudioHost;

internal static class StudioWorkflowsRegistration
{
    internal static IServiceCollection AddStudioWorkflows(this IServiceCollection services)
    {
        services.AddWorkflowsModule().AddUIHintHandler<StepFieldAccessUIHintHandler>();
        var history = services.Last(service => service.ServiceType == typeof(IWorkflowDefinitionHistoryService));
        return services.Replace(ServiceDescriptor.Scoped<IWorkflowDefinitionHistoryService>(provider =>
            new RefusedRollback(
                (IWorkflowDefinitionHistoryService)ActivatorUtilities.CreateInstance(provider, history.ImplementationType!),
                provider.GetRequiredService<IUserMessageService>())));
    }
}
