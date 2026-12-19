using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #91: a real worker host (Elsa workers removed so a pass is deterministic) that
/// either runs the ExecutionWorker poll or lets a test call one reconcile pass directly.
/// RestartAsync builds WorkerHost twice against the same database.
/// </summary>
public sealed class ExecutionWorkerHarness : IAsyncDisposable
{
    private WebApplication? host;
    private bool started;

    public async Task RestartAsync()
    {
        await DisposeHostAsync();
        host = Build(includeWorker: true);
        await host.StartAsync();
        started = true;
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        host ??= Build(includeWorker: false);
        await host.Services.GetRequiredService<IExecutionProcessor>().ReconcileAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync() => await DisposeHostAsync();

    private async Task DisposeHostAsync()
    {
        if (host is null)
            return;
        if (started)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await host.StopAsync(stop.Token); }
            catch (OperationCanceledException) { }
        }
        await host.DisposeAsync();
        host = null;
        started = false;
    }

    private static WebApplication Build(bool includeWorker) => WorkerHost.Build(Arguments(), services =>
    {
        services.RemoveAll<IHostedService>();
        if (includeWorker)
            services.AddHostedService<ExecutionWorker>();
    });

    private static string[] Arguments() =>
    [
        $"--Applications:ConnectionString={SharedTablesFixture.ConnectionStringFor("applications")}",
        $"--Applications:AppConnectionString={SharedTablesFixture.ConnectionStringFor("app")}",
        $"--Access:ConnectionString={SharedTablesFixture.ConnectionStringFor("access")}",
        $"--Records:ConnectionString={SharedTablesFixture.ConnectionStringFor("records")}",
        $"--Workflows:ConnectionString={SharedTablesFixture.ConnectionStringFor("workflows")}",
        $"--Endpoints:ConnectionString={SharedTablesFixture.ConnectionStringFor("app")}",
        $"--Audit:ConnectionString={SharedTablesFixture.ConnectionStringFor("audit")}",
        "--Endpoints:ExecutionPollInterval=00:00:00.1",
        "--Logging:LogLevel:Default=Warning",
    ];
}
