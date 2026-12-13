using EgxGenesis.Worker;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Elsa's ScheduledTimer can fire after a host shuts down and log an error from a thread-pool
/// callback. On Windows the default builder's Event Log provider then throws
/// ObjectDisposedException, which crashes the whole test process. Neither host writes to the
/// Windows Event Log, so logging after shutdown must never throw.
/// </summary>
public sealed class LoggingShutdownTests
{
    [Fact]
    public void Api_host_logs_after_shutdown_without_throwing()
    {
        ILogger logger;
        using (var factory = new WebApplicationFactory<Program>())
            logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("late-timer");

        logger.LogError("A recurring task fired after the host stopped.");
    }

    [Fact]
    public async Task Worker_host_logs_after_shutdown_without_throwing()
    {
        ILogger logger;
        await using (var app = WorkerHost.Build([]))
            logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("late-timer");

        logger.LogError("A recurring task fired after the host stopped.");
    }
}
