using EgxGenesis.Modules.Records;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Worker;

/// <summary>
/// The Mayan push worker (ADR-0059): only Clean Attachments have an operation row; one
/// durable claim per Attachment, reconcile by correlation before any create, SHA-256
/// verification before the link is stored. Also enqueues the non-destructive backfill of
/// pre-existing Clean rows, checks Genesis-owned document-type retention, and checks that
/// OCR text is searchable.
/// </summary>
public sealed class MayanPushWorker(
    IConfiguration configuration,
    IMayanAttachments mayan,
    ILogger<MayanPushWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!mayan.Enabled) return;
        var interval = TimeSpan.FromMilliseconds(configuration.GetValue("Mayan:PushPollMilliseconds", 2000));
        var lastRetentionCheck = DateTimeOffset.MinValue;
        var lastIntegrityCheck = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                while (await mayan.PushNextAsync(stoppingToken))
                {
                }
                await mayan.BackfillAsync(20, stoppingToken);
                await mayan.CheckSearchReadinessAsync(10, stoppingToken);
                if (DateTimeOffset.UtcNow - lastIntegrityCheck > TimeSpan.FromMinutes(5))
                {
                    await mayan.CheckIntegrityAsync(10, stoppingToken);
                    lastIntegrityCheck = DateTimeOffset.UtcNow;
                }
                if (DateTimeOffset.UtcNow - lastRetentionCheck > TimeSpan.FromMinutes(5))
                {
                    await mayan.CheckRetentionAsync(stoppingToken);
                    lastRetentionCheck = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Mayan push iteration failed; the next tick retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
