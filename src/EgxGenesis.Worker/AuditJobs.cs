using EgxGenesis.Modules.Audit;
using EgxGenesis.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Worker;

// The audit job (ADR-0023, issue #58): verifies the hash chain and forwards new records
// to the external store, continuously. Disabled (with one log line) until the deployment
// sets Audit:ReaderConnectionString and Audit:ForwardPath.
internal sealed class AuditJobs(ILogger<AuditJobs> logger, IConfiguration configuration) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration["Audit:ReaderConnectionString"] is not { } reader
            || configuration["Audit:ForwardPath"] is not { } forwardPath)
        {
            logger.LogInformation(
                "Audit job disabled: set Audit:ReaderConnectionString and Audit:ForwardPath (ADR-0023).");
            return;
        }

        var interval = TimeSpan.FromSeconds(
            int.TryParse(configuration["Audit:IntervalSeconds"], out var seconds) ? seconds : 60);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(reader, forwardPath, stoppingToken);
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Audit job iteration failed; retrying in {Interval}", interval);
            }
        }
    }

    /// <summary>One verify-and-forward pass; exposed so tests run it deterministically.</summary>
    internal async Task RunOnceAsync(string reader, string forwardPath, CancellationToken cancellationToken)
    {
        var breaks = await AuditChainVerifier.VerifyAsync(reader, cancellationToken);
        foreach (var chainBreak in breaks)
        {
            PlatformMetrics.AuditChainBreaks.Add(1);
            logger.LogCritical("Audit chain broken at seq {Seq}: {Reason} (ADR-0023)",
                chainBreak.Seq, chainBreak.Reason);
        }

        var forwarded = await AuditForwarder.ForwardAsync(reader, forwardPath, cancellationToken);
        if (forwarded > 0)
            logger.LogInformation("Forwarded {Count} audit records to the external store", forwarded);
        if (await AuditForwarder.LastForwardedAtAsync(forwardPath, cancellationToken) is { } occurredAt)
            PlatformMetrics.SetAuditForwardLag((DateTimeOffset.UtcNow - occurredAt).TotalSeconds);
    }
}
