using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Worker;

internal sealed record WorkflowRefreshRequest(Guid ApplicationId, int ReleaseNo);

internal static class WorkflowRefresh
{
    public static void MapWorkflowRefresh(this WebApplication app)
    {
        app.MapPost("/internal/releases/refresh", async (HttpContext context, IConfiguration configuration,
            WorkflowRefreshRequest? body) =>
        {
            var expected = configuration["Platform:InternalToken"];
            if (string.IsNullOrEmpty(expected) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(context.Request.Headers["X-Internal-Token"].ToString()),
                    Encoding.UTF8.GetBytes(expected)))
                return Results.Unauthorized();

            var engine = context.RequestServices.GetRequiredService<IWorkflowEngine>();
            if (body is null)
                await engine.RefreshDefinitionsAsync(context.RequestAborted);
            else
                await engine.RefreshDefinitionsAsync(body.ApplicationId, context.RequestAborted);
            return Results.NoContent();
        }).AllowAnonymous(); // #190 allowlist: the X-Internal-Token check above is the guard (ADR-0045).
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
                logger.LogWarning(exception, "Workflow Release sync failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
