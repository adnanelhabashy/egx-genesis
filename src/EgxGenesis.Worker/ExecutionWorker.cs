using EgxGenesis.Modules.Endpoints;

namespace EgxGenesis.Worker;

// #91: claims Accepted Executions (and stale Claimed ones) on a short poll and runs
// their Endpoint target as the caller. A failed pass leaves the rows for the next poll.
internal sealed class ExecutionWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<ExecutionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Endpoints:ExecutionPollInterval", TimeSpan.FromSeconds(1));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IExecutionProcessor>()
                    .ReconcileAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Execution pass failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
