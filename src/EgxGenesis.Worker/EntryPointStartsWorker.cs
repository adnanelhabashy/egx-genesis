using EgxGenesis.Modules.Workflows;
using Quartz;

namespace EgxGenesis.Worker;

// #178, step 4: the worker claims every Reserved start on a short poll, so a Business User's
// click starts the Workflow promptly. The claim itself is what keeps a retry or a second host
// from starting the same attempt twice.
internal sealed class EntryPointStartWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<EntryPointStartWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Workflows:StartPollInterval", TimeSpan.FromSeconds(1));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IWorkflowStartProcessor>()
                    .ProcessPendingAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Entry Point start pass failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

// #178, step 5: the sweep adopts an instance the crashed host started, or starts a Reserved
// row no host claimed, and leaves a live Starting claim alone.
internal sealed class EntryPointStartReconcileWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<EntryPointStartReconcileWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Workflows:StartReconcileInterval", TimeSpan.FromSeconds(60));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IEntryPointStarts>()
                    .ReconcileStartsAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Entry Point start reconciliation failed; the next pass retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

// #178, step 6: one clustered Quartz trigger fires the Entry Point cron dispatcher every
// minute. Every host registers the same job and trigger; the store is shared, so the cluster
// fires it once, and the startId of each fire is identical on any host that does fire it.
internal sealed class EntryPointScheduleRegistrar(
    ISchedulerFactory schedulers, ILogger<EntryPointScheduleRegistrar> logger) : BackgroundService
{
    internal static readonly JobKey JobKey = new("entry-point-schedule", "egx");
    internal static readonly TriggerKey TriggerKey = new("entry-point-schedule", "egx");

    // A background task, not IHostedService.StartAsync: registering the trigger must never
    // hold the worker's start (Quartz's scheduler starts in its own hosted service).
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var scheduler = await schedulers.GetScheduler(stoppingToken);
            var job = JobBuilder.Create<EntryPointScheduleJob>()
                .WithIdentity(JobKey)
                .WithDescription("Fires each Entry Point's cron (UTC, minute resolution).")
                .StoreDurably()
                .Build();
            var trigger = TriggerBuilder.Create()
                .WithIdentity(TriggerKey)
                .ForJob(job)
                .WithCronSchedule("0 * * * * ?")
                .Build();
            // Replacing an existing trigger is idempotent: the second host and a restart keep
            // one trigger, and the cluster still fires it once.
            await scheduler.ScheduleJobs(
                new Dictionary<IJobDetail, IReadOnlyCollection<ITrigger>>
                {
                    [job] = [trigger],
                }, replace: true, stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The cron dispatch is a background concern: a scheduler that is not ready must
            // not take the worker, which also serves starts and resumes, down.
            logger.LogWarning(exception, "Scheduling the Entry Point cron dispatcher failed.");
        }
    }

}
