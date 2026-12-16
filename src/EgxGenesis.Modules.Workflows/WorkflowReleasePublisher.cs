using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Workflows;

public sealed class WorkflowTimerTriggerException(string workflowKey)
    : Exception($"{workflowKey}: scheduled starts come from an EntryPoint cron (#178)");

public interface IWorkflowReleasePublisher
{
    Task<IReadOnlyList<WorkflowReleasePin>> PublishAsync(Guid applicationId,
        CancellationToken cancellationToken = default);
}

internal sealed class WorkflowReleasePublisher(ITenantScopeFactory tenants, IApplications applications,
    PluginRegistry plugins)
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
        var materializer = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionService>();
        var definitions = await store.FindManyAsync(new WorkflowDefinitionFilter
        {
            VersionOptions = VersionOptions.Latest,
        }, cancellationToken);

        // Scheduled starts are rejected before any Definition Version is published (#210);
        // cron EntryPoints are #178's seam.
        foreach (var definition in definitions)
        {
            if (await HasScheduledStartAsync(materializer, definition, cancellationToken))
                throw new WorkflowTimerTriggerException(definition.Name ?? definition.DefinitionId);
        }

        // #163 / ADR-0056: a Workflow using a plugin Activity needs that plugin enabled for the
        // Application before any Definition Version is published.
        var enabledPlugins = (await applications.GetEnabledPluginsAsync(applicationId, cancellationToken))
            .Select(enabled => enabled.PluginId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var definition in definitions.OrderBy(definition => definition.DefinitionId, StringComparer.Ordinal))
        {
            foreach (var activityType in PluginActivities.TypesIn(definition.StringData))
            {
                if (plugins.TryGetPlugin(activityType, out var plugin)
                    && !enabledPlugins.Contains(plugin.Manifest.Id))
                    throw new InvalidOperationException($"plugin_disabled: {plugin.Manifest.Id}");
            }
        }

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
            var steps = DefinitionValidator.ExtractStepEndpoints(definition.DefinitionId, definition.StringData);
            if (steps.Count == 0 && !string.IsNullOrWhiteSpace(definition.StringData))
            {
                var workflow = await materializer.MaterializeWorkflowAsync(definition, cancellationToken);
                steps = ExtractFromActivities(definition.DefinitionId, workflow.Root);
            }
            pins.Add(new WorkflowReleasePin(definition.DefinitionId, definition.Version, definition.Id,
                steps.Count == 0 ? null : steps));
        }
        return pins;
    }

    private static IReadOnlyList<WorkflowStepEndpointSpec> ExtractFromActivities(string workflowKey, ActivityNode? root)
    {
        if (root is null)
            return [];
        var specs = new List<WorkflowStepEndpointSpec>();
        var visited = new HashSet<ActivityNode>(ReferenceEqualityComparer.Instance);
        Visit(root);
        return specs;

        void Visit(ActivityNode node)
        {
            if (!visited.Add(node))
                return;
            if (node.Activity is HumanTaskActivity humanTask
                && humanTask.Endpoint?.Expression?.Value is true
                && humanTask.FormKey?.Expression?.Value is string formKey
                && !string.IsNullOrWhiteSpace(formKey)
                && humanTask.AllowedOutcomes?.Expression?.Value is string[] outcomes)
            {
                foreach (var outcome in outcomes.Where(o => !string.IsNullOrWhiteSpace(o))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                    specs.Add(new WorkflowStepEndpointSpec(workflowKey, humanTask.Id, outcome.Trim(), formKey));
            }
            foreach (var child in node.Children)
                Visit(child);
        }
    }

    private static async Task<bool> HasScheduledStartAsync(IWorkflowDefinitionService materializer,
        WorkflowDefinition definition, CancellationToken cancellationToken)
    {
        if (definition.IsPublished)
            return false;
        if (DefinitionValidator.HasScheduledStart(definition.StringData ?? ""))
            return true;
        if (definition.StringData is null)
            return false;
        var workflow = await materializer.MaterializeWorkflowAsync(definition, cancellationToken);
        return HasScheduledRoot(workflow.Root);
    }

    private static bool HasScheduledRoot(ActivityNode? root) =>
        root?.Activity is Elsa.Scheduling.Activities.Timer or Elsa.Scheduling.Activities.Cron
        || root?.Activity?.Type is "Timer" or "Cron" or "Elsa.Timer" or "Elsa.Cron";
}
