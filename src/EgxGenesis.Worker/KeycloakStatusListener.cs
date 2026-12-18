using EgxGenesis.Modules.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Worker;

/// <summary>
/// Background listener that polls Keycloak admin events every <c>UserStatus:PollSeconds</c> (default 15 s)
/// using <see cref="TimeProvider"/> and evicts changed users from the status cache (ADR-0031, #245).
/// Disabled (with one log line) until <c>Keycloak:AdminBaseUrl</c> and <c>Keycloak:AdminClientSecret</c> are set.
/// </summary>
internal sealed class KeycloakStatusListener(
    KeycloakStatusPoller poller,
    TimeProvider time,
    IConfiguration configuration,
    ILogger<KeycloakStatusListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(configuration["Keycloak:AdminBaseUrl"])
            || string.IsNullOrWhiteSpace(configuration["Keycloak:AdminClientSecret"]))
        {
            logger.LogInformation(
                "Keycloak status listener disabled: set Keycloak:AdminBaseUrl and Keycloak:AdminClientSecret (ADR-0031).");
            return;
        }

        var pollSeconds = int.TryParse(configuration["UserStatus:PollSeconds"], out var seconds) && seconds > 0
            ? seconds
            : 15;
        var interval = TimeSpan.FromSeconds(pollSeconds);
        var lastPoll = time.GetUtcNow();
        using var timer = new PeriodicTimer(interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var pollStarted = time.GetUtcNow();
                try
                {
                    await poller.PollOnceAsync(lastPoll, stoppingToken);
                    lastPoll = pollStarted;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Keycloak status poll failed; retrying in {Interval}.", interval);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
