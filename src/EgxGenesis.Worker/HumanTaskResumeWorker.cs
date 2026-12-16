using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;

namespace EgxGenesis.Worker;

internal sealed class HumanTaskResumeWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<HumanTaskResumeWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Workflows:ResumePollInterval", TimeSpan.FromSeconds(1));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IWorkflowResumeProcessor>()
                    .ReconcileAsync(stoppingToken);
                // #74: the Admin's cancel requests run on the same poll.
                await scope.ServiceProvider.GetRequiredService<IWorkflowCancelProcessor>()
                    .ReconcileAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                PlatformMetrics.ResumeFailures.Add(1);
                logger.LogWarning(exception, "Human Task resume reconciliation failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
