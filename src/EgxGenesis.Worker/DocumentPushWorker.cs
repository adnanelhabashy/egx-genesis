using EgxGenesis.Modules.Records;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Worker;

/// <summary>
/// The document push worker (ADR-0059): only Clean Attachments have an operation row; one
/// durable claim per Attachment, reconcile by correlation before any create, SHA-256
/// verification before the link is stored. Also enqueues the non-destructive backfill of
/// pre-existing Clean rows, checks Genesis-owned document-type retention, and checks that
/// OCR text is searchable.
/// </summary>
public sealed class DocumentPushWorker(
    IConfiguration configuration,
    IDocumentPushes pushes,
    ILogger<DocumentPushWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!pushes.Enabled) return;
        var interval = TimeSpan.FromMilliseconds(configuration.GetValue("Mayan:PushPollMilliseconds", 2000));
        var lastRetentionCheck = DateTimeOffset.MinValue;
        var lastIntegrityCheck = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                while (await pushes.PushNextAsync(stoppingToken))
                {
                }
                await pushes.BackfillAsync(20, stoppingToken);
                await pushes.CheckSearchReadinessAsync(10, stoppingToken);
                if (DateTimeOffset.UtcNow - lastIntegrityCheck > TimeSpan.FromMinutes(5))
                {
                    await pushes.CheckIntegrityAsync(10, stoppingToken);
                    lastIntegrityCheck = DateTimeOffset.UtcNow;
                }
                if (DateTimeOffset.UtcNow - lastRetentionCheck > TimeSpan.FromMinutes(5))
                {
                    await pushes.CheckRetentionAsync(stoppingToken);
                    lastRetentionCheck = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Document push iteration failed; the next tick retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
