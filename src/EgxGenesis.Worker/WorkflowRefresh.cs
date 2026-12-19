using System.Text.Json;
using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;

namespace EgxGenesis.Worker;

internal sealed record WorkflowRefreshRequest(Guid ApplicationId, int ReleaseNo);

internal sealed record WorkflowImportRequest(Guid ApplicationId, IReadOnlyList<WorkflowImportItem>? Workflows);

internal sealed record WorkflowImportItem(string Key, int Version, string Content);

internal static class WorkflowRefresh
{
    public static void MapWorkflowRefresh(this WebApplication app)
    {
        app.MapPost("/internal/releases/refresh", async (HttpContext context, IConfiguration configuration,
            WorkflowRefreshRequest? body) =>
        {
            if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
                return refused;
            var engine = context.RequestServices.GetRequiredService<IWorkflowEngine>();
            if (body is null)
                await engine.RefreshDefinitionsAsync(context.RequestAborted);
            else
                await engine.RefreshDefinitionsAsync(body.ApplicationId, context.RequestAborted);
            return Results.NoContent();
        }).RequireAuthorization(ServiceIdentityAuthentication.Policy);

        // #225: the Api host never writes an Elsa Definition Version. An import's packaged
        // Workflow versions are saved and published here, in the Application's Elsa tenant
        // (the tenant scope pattern of WorkflowReleasePublisher), and answered as the exact pins
        // the Release Manifest records.
        app.MapPost("/internal/workflows/import", async (HttpContext context, WorkflowImportRequest? body) =>
        {
            if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
                return refused;
            if (body is null || body.Workflows is null || body.Workflows.Count == 0)
                return Results.BadRequest(new { error = "invalid_request", errors = new[] { "No Workflow was sent." } });
            await using var tenant = context.RequestServices.GetRequiredService<ITenantScopeFactory>()
                .CreateScope(new Tenant
                {
                    Id = body.ApplicationId.ToString(),
                    Name = body.ApplicationId.ToString(),
                });
            var publisher = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var store = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var pins = new List<WorkflowReleasePin>();
            foreach (var workflow in body.Workflows)
            {
                if (string.IsNullOrWhiteSpace(workflow.Key) || workflow.Version < 1
                    || string.IsNullOrWhiteSpace(workflow.Content)
                    || RootActivity(workflow.Content) is not { } stringData)
                    return Results.BadRequest(new
                    {
                        error = "invalid_request",
                        errors = new[] { $"Workflow \"{workflow.Key}\" is not a JSON object." },
                    });

                // A retry after a failed Release write finds the version already saved: the same
                // content is published again, different content is refused.
                var definition = await store.FindAsync(new WorkflowDefinitionFilter
                {
                    DefinitionId = workflow.Key,
                    VersionOptions = VersionOptions.SpecificVersion(workflow.Version),
                }, context.RequestAborted);
                if (definition is null)
                {
                    definition = await publisher.NewAsync(null, context.RequestAborted);
                    definition.DefinitionId = workflow.Key;
                    definition.Version = workflow.Version;
                    definition.Name = workflow.Key;
                    definition.StringData = stringData;
                }
                else if (!string.Equals(definition.StringData, stringData, StringComparison.Ordinal))
                {
                    return Results.BadRequest(new
                    {
                        error = "workflow_conflict",
                        errors = new[]
                        {
                            $"Workflow \"{workflow.Key}\" version {workflow.Version} already exists with different content.",
                        },
                    });
                }

                PublishWorkflowDefinitionResult published;
                try
                {
                    published = await publisher.PublishAsync(definition, context.RequestAborted);
                }
                catch (DbUpdateException exception) when (exception.InnerException is PostgresException
                           { SqlState: PostgresErrorCodes.UniqueViolation })
                {
                    // Elsa's unique index on (DefinitionId, Version) is database-wide, not per
                    // tenant: this exact version already exists in another Application's tenant,
                    // so the package cannot be imported here.
                    return Results.BadRequest(new
                    {
                        error = "workflow_version_exists",
                        errors = new[]
                        {
                            $"Workflow \"{workflow.Key}\" version {workflow.Version} already exists in this platform.",
                        },
                    });
                }
                if (!published.Succeeded)
                    return Results.BadRequest(new
                    {
                        error = "workflow_invalid",
                        errors = published.ValidationErrors
                            .Select(error => $"{workflow.Key}: {error.Message}").ToArray(),
                    });
                var steps = DefinitionValidator.ExtractStepEndpoints(workflow.Key, definition.StringData);
                pins.Add(new WorkflowReleasePin(definition.DefinitionId, definition.Version, definition.Id,
                    steps.Count == 0 ? null : steps));
            }
            return Results.Ok(new { pins });
        }).RequireAuthorization(ServiceIdentityAuthentication.Policy);
    }

    // Elsa's Json materializer reads the root activity; a packaged Workflow may wrap it in
    // {"root": {...}} the way a Definition Draft does (#210).
    private static string? RootActivity(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            return root.TryGetProperty("root", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object
                ? wrapped.GetRawText()
                : root.GetRawText();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// A worker that misses the direct refresh catches up when an active Release changes (ADR-0045).
// A restarted worker's local Elsa caches are initially empty.
internal sealed class WorkflowReleaseSync(
    IApplications applications, IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<WorkflowReleaseSync> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IReadOnlyDictionary<Guid, ActiveRelease>? previous = null;
        var interval = configuration.GetValue("Platform:ReleaseSyncInterval", TimeSpan.FromSeconds(30));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                var active = await applications.GetActiveReleasesAsync(stoppingToken);
                var changed = active.Where(release => previous is null
                    || !previous.TryGetValue(release.Key, out var seen) || seen != release.Value).ToArray();
                if (changed.Length > 0)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var engine = scope.ServiceProvider.GetRequiredService<IWorkflowEngine>();
                    foreach (var release in changed)
                        await engine.RefreshDefinitionsAsync(release.Key, stoppingToken);
                    previous = active;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                PlatformMetrics.HostRefreshFailures.Add(1);
                logger.LogWarning(exception, "Workflow Release sync failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
