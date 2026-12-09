using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Workflows;

public interface IWorkflowReleasePublisher
{
    Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
        CancellationToken cancellationToken = default);
}

internal sealed class WorkflowReleasePublisher(ITenantScopeFactory tenants)
    : IWorkflowReleasePublisher
{
    public async Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        await using var tenant = tenants.CreateScope(new Tenant
        {
            Id = applicationId.ToString(),
            Name = applicationId.ToString(),
        });
        var store = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        var publisher = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
        var definitions = await store.FindManyAsync(new WorkflowDefinitionFilter
        {
            VersionOptions = VersionOptions.Latest,
        }, cancellationToken);

        var pins = new List<WorkflowReleasePin>();
        foreach (var definition in definitions.OrderBy(definition => definition.DefinitionId, StringComparer.Ordinal))
        {
            if (!definition.IsPublished)
            {
                var result = await publisher.PublishAsync(definition, cancellationToken);
                if (!result.Succeeded)
                    throw new InvalidOperationException(string.Join("; ",
                        result.ValidationErrors.Select(error => error.Message)));
            }
            pins.Add(new WorkflowReleasePin(definition.DefinitionId, definition.Version, definition.Id));
        }
        return pins;
    }
}
