using EgxGenesis.Modules.Integrations;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Modules.Workflows;

// The Workflow-side Incident feeds (#95, ADR-0040). The Workflows module never writes
// integrations directly: each feed calls IIncidents, which opens its own connection.
internal static class IncidentFeeds
{
    public static async Task OpenActivityFaultAsync(ActivityExecutionContext context)
    {
        var applicationId = ApplicationId(context);
        if (applicationId == Guid.Empty) return;
        IIncidents? incidents;
        try { incidents = context.GetService<IIncidents>(); }
        catch (InvalidOperationException) { return; }
        if (incidents is null) return;
        var instanceId = context.WorkflowExecutionContext.Id;
        var activityId = context.Activity.Id;
        try
        {
            await incidents.OpenAsync(applicationId, new IncidentSource(
                "activity_faulted", $"activity:{instanceId}:{activityId}",
                IncidentIdentity.ToGuid(instanceId), activityId, null, 1,
                "activity_faulted", "activity_faulted")
            {
                WorkflowInstanceRef = instanceId,
            }, context.CancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.GetService<ILoggerFactory>()?.CreateLogger("IncidentFeeds").LogWarning(error,
                "Could not open the activity_faulted Incident.");
        }
    }

    private static Guid ApplicationId(ActivityExecutionContext context)
    {
        if (context.WorkflowInput.TryGetValue("ApplicationId", out var input))
        {
            if (input is Guid id) return id;
            if (input is string text && Guid.TryParse(text, out var parsed)) return parsed;
        }
        return context.GetVariable<object>("ApplicationId") switch
        {
            Guid id => id,
            string text when Guid.TryParse(text, out var parsed) => parsed,
            _ => Guid.Empty,
        };
    }
}
