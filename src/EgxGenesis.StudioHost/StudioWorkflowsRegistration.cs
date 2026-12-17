using Elsa.Studio.Extensions;
using Elsa.Studio.Workflows.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.StudioHost;

internal static class StudioWorkflowsRegistration
{
    internal static IServiceCollection AddStudioWorkflows(this IServiceCollection services) =>
        services.AddWorkflowsModule().AddUIHintHandler<StepFieldAccessUIHintHandler>();
}
