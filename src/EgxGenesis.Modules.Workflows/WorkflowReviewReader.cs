using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Mappers;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Workflows;

/// <summary>One Workflow as Review compares it (#527): what the next Publish releases beside
/// what the active Release runs. Either side is null when the Workflow is not on it.</summary>
public sealed record WorkflowReviewItem(string DefinitionId, string Name, string? Draft, string? Active);

public interface IWorkflowReviewReader
{
    Task<IReadOnlyList<WorkflowReviewItem>> ReadAsync(Guid applicationId,
        CancellationToken cancellationToken = default);
}

/// <summary>Workflow Drafts live only in Elsa's tables. This reads the same latest Versions
/// <see cref="WorkflowReleasePublisher"/> publishes, and the exact Versions the active Release
/// pins, which after a Rollback are not the newest published ones.</summary>
internal sealed class WorkflowReviewReader(ITenantScopeFactory tenants, IApplications applications)
    : IWorkflowReviewReader
{
    // The rest of Elsa's model is bookkeeping that differs between any two Versions.
    private static readonly string[] Reviewed =
        ["name", "description", "variables", "inputs", "outputs", "outcomes", "customProperties", "options", "root"];

    public async Task<IReadOnlyList<WorkflowReviewItem>> ReadAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        var pins = (await applications.GetActiveReleaseWorkflowsAsync(applicationId, cancellationToken))
            .ToDictionary(pin => pin.DefinitionId, pin => pin.VersionId, StringComparer.Ordinal);
        await using var tenant = tenants.CreateScope(new Tenant
        {
            Id = applicationId.ToString(),
            Name = applicationId.ToString(),
        });
        var store = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        var mapper = tenant.ServiceProvider.GetRequiredService<WorkflowDefinitionMapper>();
        var serializer = tenant.ServiceProvider.GetRequiredService<IApiSerializer>();

        var latest = (await store.FindManyAsync(new WorkflowDefinitionFilter
        {
            VersionOptions = VersionOptions.Latest,
        }, cancellationToken)).ToDictionary(definition => definition.DefinitionId, StringComparer.Ordinal);

        var items = new List<WorkflowReviewItem>();
        foreach (var definitionId in latest.Keys.Union(pins.Keys).Order(StringComparer.Ordinal))
        {
            var draft = latest.GetValueOrDefault(definitionId);
            var active = pins.GetValueOrDefault(definitionId) is not { } versionId ? null
                : versionId == draft?.Id ? draft
                : await store.FindAsync(new WorkflowDefinitionFilter { Id = versionId }, cancellationToken);
            var draftContent = await ContentAsync(draft);
            var activeContent = ReferenceEquals(active, draft) ? draftContent : await ContentAsync(active);
            // Deleted in Elsa while the active Release still pins it: a change, so never null on both sides.
            items.Add(new WorkflowReviewItem(definitionId, draft?.Name ?? active?.Name ?? definitionId,
                draftContent, draft is null ? activeContent ?? "{}" : activeContent));
        }
        return items;

        async Task<string?> ContentAsync(WorkflowDefinition? definition)
        {
            if (definition is null)
                return null;
            var model = JsonNode.Parse(serializer.Serialize(
                await mapper.MapAsync(definition, cancellationToken)))!.AsObject();
            var content = new JsonObject();
            foreach (var property in Reviewed)
                content[property] = model[property]?.DeepClone();
            return content.ToJsonString();
        }
    }
}
