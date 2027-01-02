using Elsa.Workflows;
using Elsa.Workflows.Management.Models;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.StudioHost;

/// <summary>T27: a graphical Workflow saved in Elsa Studio gets its platform Workflow Draft in
/// the same Application scope, so the EntryPoint picker lists it and Publish validates the
/// canonical graph (the Elsa Definition stays the executable version).</summary>
internal sealed class SyncSavedWorkflowDraft(IApplications applications, ILogger<SyncSavedWorkflowDraft> logger)
    : IGlobalPostProcessor, IPostProcessor
{
    public async Task PostProcessAsync(IPostProcessorContext context, CancellationToken cancellationToken)
    {
        if (context.HasExceptionOccurred || context.HttpContext.Response.StatusCode >= 400)
            return;
        if (context.Request is not SaveWorkflowDefinitionRequest { Model: { } model })
            return;
        if (string.IsNullOrWhiteSpace(model.DefinitionId) || model.Root is null)
            return;
        var http = context.HttpContext;
        if (ApplicationHost.ApplicationOf(http) is not { } application
            || DesignTimeAuthorization.ActorId(http.User) is not { } actorId)
            return;
        var serializer = http.RequestServices.GetRequiredService<IActivitySerializer>();
        var content = WorkflowDraftNormalizer.NormalizeRoot(serializer.Serialize(model.Root));
        var key = new DefinitionKey(DefinitionKind.Workflow, model.DefinitionId);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var current = await applications.GetDraftAsync(application.Id, key, cancellationToken);
                if (current is not null && current.Content == content)
                    return;
                await applications.SaveDraftAsync(application.Id, actorId, DefinitionKind.Workflow,
                    model.DefinitionId, content, current?.Revision ?? 0, cancellationToken);
                return;
            }
            catch (RevisionConflictException)
            {
                // Another save won the revision; the next attempt reads the current revision.
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // The Elsa save already succeeded; a sync failure must be visible in the logs, and
                // the next save retries the platform Draft.
                logger.LogError(error, "Could not sync the platform Workflow Draft for {DefinitionId}.",
                    model.DefinitionId);
                return;
            }
        }
        logger.LogWarning("Could not sync the platform Workflow Draft for {DefinitionId} after a revision conflict.",
            model.DefinitionId);
    }
}
