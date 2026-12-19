using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations.Activities;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Endpoints;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IEndpoints
{
    Task<string> Dispatch(string request);
}

internal sealed class EndpointsModule : IEndpoints
{
    public Task<string> Dispatch(string request) => throw new NotImplementedException();
}

public static class EndpointsModuleRegistration
{
    public static IServiceCollection AddEndpointsModule(
        this IServiceCollection services, Func<IServiceProvider, string>? connectionString = null)
    {
        services.AddSingleton<IEndpoints, EndpointsModule>()
            .AddSingleton<ActiveRouteCache>(sp => new ActiveRouteCache(
                sp.GetRequiredService<IApplications>(), sp.GetService<IInlineConstraintResolver>()))
            .AddSingleton<IEndpointIdempotency, EndpointIdempotency>()
            .AddSingleton<IExecutions>(sp => new Executions(
                connectionString is null
                    ? () => throw new InvalidOperationException("Endpoints:ConnectionString is required (ADR-0053).")
                    : () => connectionString(sp),
                sp.GetService<EgxGenesis.Modules.Audit.IAudit>()))
            .AddSingleton<IExecutionProcessor>(sp => new ExecutionProcessor(
                connectionString is null
                    ? throw new InvalidOperationException("Endpoints:ConnectionString is required (ADR-0053).")
                    : connectionString(sp),
                sp))
            .AddSingleton<IEndpointDispatcher>(sp => new EndpointDispatcher(
                sp.GetRequiredService<EgxGenesis.Modules.Access.IAccess>(),
                sp.GetRequiredService<EgxGenesis.Modules.Access.IPartnerScope>(),
                sp.GetRequiredService<IEndpointIdempotency>(),
                sp.GetRequiredService<IEndpointTargets>(),
                connectionString is null
                    ? () => throw new InvalidOperationException("Endpoints:ConnectionString is required (ADR-0053).")
                    : () => connectionString(sp),
                sp.GetService<EgxGenesis.Modules.Access.IServiceIdentities>(),
                sp.GetService<EgxGenesis.Modules.Audit.IAudit>(),
                sp.GetRequiredService<IExecutions>()))
            .AddSingleton<IEndpointCaller>(sp => new EndpointCaller(
                sp.GetRequiredService<EgxGenesis.Modules.Access.IServiceIdentities>(),
                sp.GetRequiredService<IApplications>(),
                sp.GetRequiredService<ActiveRouteCache>(),
                sp.GetRequiredService<IEndpointTargets>(),
                sp.GetRequiredService<EgxGenesis.Modules.Audit.IAudit>(),
                sp,
                connectionString is null
                    ? () => throw new InvalidOperationException("Endpoints:ConnectionString is required (ADR-0053).")
                    : () => connectionString(sp)))
            .AddSingleton<StepActions>(sp => new StepActions(
                sp.GetRequiredService<IApplications>(),
                sp.GetRequiredService<EgxGenesis.Modules.Workflows.IWorkflows>(),
                sp.GetRequiredService<EgxGenesis.Modules.Workflows.IEntryPointStarts>(),
                sp.GetRequiredService<EgxGenesis.Modules.Records.IRecords>(),
                sp.GetService<EgxGenesis.Modules.Audit.IAudit>()))
            .AddSingleton<IStepActions>(sp => sp.GetRequiredService<StepActions>())
            .AddSingleton<WorkflowEndpointTarget>()
            .AddSingleton<RecordsEndpointTarget>()
            .AddSingleton<IEndpointTargets, CompositeEndpointTargets>();
        return services;
    }
}
