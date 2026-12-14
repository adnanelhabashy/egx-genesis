using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Worker;

// #83: fires due Human Task reminders and escalations every 30 s on the shared clock (#192).
// A tick that claims nothing is the normal case; the next pass retries a failed one.
internal sealed class HumanTaskTimerWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider clock,
    ILogger<HumanTaskTimerWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Workflows:TimerPollInterval", TimeSpan.FromSeconds(30));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IReminderWorker>()
                    .TickAsync(clock.GetUtcNow(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Human Task timer pass failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
