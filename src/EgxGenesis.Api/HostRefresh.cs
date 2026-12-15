using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Observability;

namespace EgxGenesis.Api;

/// <summary>One host's last refresh of an Application's active Release (#217): what the
/// Admin's host table shows, so a host that missed a refresh is visible before the safety net.</summary>
public sealed record HostStatus(string Name, int? ActiveRelease, string LastResult, DateTimeOffset? LastRefreshedAt);

/// <summary>
/// The active Release numbers this host has confirmed (ADR-0045). Publish and Rollback set it
/// directly on the acting host and through the internal refresh Endpoint on every peer; the
/// runtime surfaces read it from the tickets that need routing decisions.
/// </summary>
public sealed class ActiveReleaseCache
{
    private readonly ConcurrentDictionary<Guid, ActiveRelease> active = new();
    private readonly ConcurrentDictionary<(Guid ApplicationId, string Host), HostStatus> statuses = new();

    public int? Get(Guid applicationId) =>
        active.TryGetValue(applicationId, out var release) ? release.ReleaseNo : null;

    /// <summary>Records this host's own refresh result under its authority (#217): a host that
    /// failed stays "failed" until it reports a successful refresh of its own.</summary>
    public void RecordHostStatus(Guid applicationId, string host, int? activeRelease, bool succeeded,
        DateTimeOffset at) =>
        statuses[(applicationId, host)] =
            new HostStatus(host, activeRelease, succeeded ? "confirmed" : "failed", at);

    public IReadOnlyList<HostStatus> GetHostStatuses(Guid applicationId) =>
        statuses.Where(entry => entry.Key.ApplicationId == applicationId)
            .Select(entry => entry.Value)
            .OrderBy(status => status.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Keeps the newer activation (#152): an older sequence, from a refresh or a
    /// sync pass that read the database before a later Publish/Rollback, is ignored.</summary>
    public void Set(Guid applicationId, ActiveRelease release) =>
        active.AddOrUpdate(applicationId, release,
            (_, current) => release.Sequence > current.Sequence ? release : current);
}

/// <summary>
/// ADR-0045's safety net: before the host serves its first request (a host that was down
/// reloads here) and then every <c>Platform:ReleaseSyncInterval</c> (default 30 seconds) the
/// active Release numbers are re-read from the database. A failed pass is logged and retried
/// at the next tick, never fatal — the database being briefly unreachable must not take a
/// serving host down.
/// </summary>
public sealed class ActiveReleaseSync(
    IApplications applications, ActiveReleaseCache cache, ActiveRouteCache routes,
    IConfiguration configuration, ILogger<ActiveReleaseSync> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await SyncOnceAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue("Platform:ReleaseSyncInterval", TimeSpan.FromSeconds(30));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await SyncOnceAsync(stoppingToken);
    }

    public async Task SyncOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var (applicationId, release) in await applications.GetActiveReleasesAsync(cancellationToken))
            {
                cache.Set(applicationId, release);
                await routes.RefreshAsync(applicationId, release, cancellationToken);
                // #217: a host that catches up here clears its own "failed" without a Publish.
                cache.RecordHostStatus(applicationId, HostAuthority.Name(configuration), release.ReleaseNo, true,
                    DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PlatformMetrics.HostRefreshFailures.Add(1);
            logger.LogWarning(ex, "Active Release sync failed; the next pass retries (ADR-0045).");
        }
    }
}

/// <summary>
/// Publish's final step (ADR-0045): POST the new active Release to every peer host's internal
/// refresh Endpoint and report the hosts that did not confirm — Publish succeeds only when
/// this list is empty. The Release is active either way; a host that missed the refresh
/// catches up on start-up or at the next safety-net pass.
/// </summary>
public sealed class ReleaseRefreshClient(HttpClient http, IReadOnlyList<Uri> hosts,
    Func<CancellationToken, Task<string>> internalToken, Uri? workerUrl = null)
{
    /// <summary>The peer APIs this host asks (#217's host status route walks them).</summary>
    public IReadOnlyList<Uri> Hosts => hosts;

    public async Task<IReadOnlyList<string>> RefreshAllAsync(
        Guid applicationId, int releaseNo, CancellationToken cancellationToken = default)
    {
        // In parallel: one slow peer must not hold Publish for the sum of every timeout.
        var results = await Task.WhenAll(hosts.Select(host => RefreshAsync(host, applicationId, releaseNo, cancellationToken)));
        return results.OfType<string>().ToList();
    }

    public Task<string?> RefreshWorkerAsync(Guid applicationId, int releaseNo, CancellationToken cancellationToken)
        => workerUrl is null
            ? Task.FromResult<string?>(null)
            : RefreshAsync(workerUrl, applicationId, releaseNo, cancellationToken);

    /// <summary>One peer's own recorded status for an Application; null when it cannot be asked.</summary>
    public async Task<IReadOnlyList<HostStatus>?> StatusAsync(Uri host, Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(host, $"/internal/releases/status?application={applicationId}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            return (await response.Content.ReadFromJsonAsync<StatusBody>(cancellationToken))?.Hosts;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private sealed record StatusBody(IReadOnlyList<HostStatus> Hosts);

    private async Task<string?> RefreshAsync(Uri host, Guid applicationId, int releaseNo, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, "/internal/releases/refresh"))
            {
                Content = JsonContent.Create(new { applicationId, releaseNo }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await internalToken(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return null;
            PlatformMetrics.HostRefreshFailures.Add(1);
            return $"{host} ({(int)response.StatusCode})";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException)
        {
            PlatformMetrics.HostRefreshFailures.Add(1);
            return $"{host} (unreachable)";
        }
    }
}

/// <summary>This host's authority (#217): the name the platform gives it, else the machine's.</summary>
internal static class HostAuthority
{
    internal static string Name(IConfiguration configuration) =>
        configuration["Platform:HostName"] is { Length: > 0 } name ? name : Environment.MachineName;
}
