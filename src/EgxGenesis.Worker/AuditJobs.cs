using EgxGenesis.Modules.Audit;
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
                var breaks = await AuditChainVerifier.VerifyAsync(reader, stoppingToken);
                foreach (var chainBreak in breaks)
                {
                    logger.LogCritical("Audit chain broken at seq {Seq}: {Reason} (ADR-0023)",
                        chainBreak.Seq, chainBreak.Reason);
                }

                var forwarded = await AuditForwarder.ForwardAsync(reader, forwardPath, stoppingToken);
                if (forwarded > 0)
                    logger.LogInformation("Forwarded {Count} audit records to the external store", forwarded);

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
}
