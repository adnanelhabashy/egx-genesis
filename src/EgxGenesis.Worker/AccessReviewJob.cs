using EgxGenesis.Modules.Access;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Worker;

/// <summary>
/// The 90-day access review job (ADR-0041, #242): hourly it advances each Partner's review,
/// enqueues the 14- and 3-day reminders and suspends the Partner's unconfirmed accounts once
/// the review is overdue. A late confirmation reactivates them through the API.
/// </summary>
public sealed class AccessReviewJob(
    IPartnerAdministration partners,
    TimeProvider clock,
    ILogger<AccessReviewJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Access review iteration failed; the next tick retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One deterministic pass; the tests run it with a fixed clock.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await partners.RunDueReviewsAsync(clock.GetUtcNow().UtcDateTime, cancellationToken);
        try
        {
            await partners.ReconcilePartnerMfaAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Partner MFA reconcile failed; the next tick retries.");
        }
    }
}
