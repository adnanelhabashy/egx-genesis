using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace EgxGenesis.Observability;

/// <summary>Incident gauges (#95, #186): current open Incidents and the age of the oldest
/// open one, per Application. The alert rule reads these on the platform meter.</summary>
public static class IncidentMetrics
{
    public const string MeterName = "EgxGenesis.Platform";
    public const string OpenGauge = "egx.incident.open";
    public const string OldestAgeGauge = "egx.incident.oldest_age_seconds";

    private sealed record Snapshot(long Open, double OldestAgeSeconds);

    private static readonly ConcurrentDictionary<Guid, Snapshot> Snapshots = new();
    private static readonly Meter Meter = new(MeterName);
    private static readonly ObservableGauge<long> OpenInstrument =
        Meter.CreateObservableGauge(OpenGauge,
            () => Snapshots.Select(pair => new Measurement<long>(pair.Value.Open,
                new KeyValuePair<string, object?>("application", pair.Key.ToString("D")))),
            "{incident}", "Current open Incidents.");
    private static readonly ObservableGauge<double> OldestAgeInstrument =
        Meter.CreateObservableGauge(OldestAgeGauge,
            () => Snapshots.Select(pair => new Measurement<double>(pair.Value.OldestAgeSeconds,
                new KeyValuePair<string, object?>("application", pair.Key.ToString("D")))),
            "s", "Seconds since the oldest open Incident was opened.");

    /// <summary>Creates both instruments on the meter at host start, before any Incident opens.</summary>
    public static void Ensure()
    {
        _ = OpenInstrument;
        _ = OldestAgeInstrument;
    }

    /// <summary>Records the Application's snapshot after OpenAsync or ActAsync.</summary>
    public static void Record(Guid applicationId, long open, DateTimeOffset? oldestOpenedAt, DateTimeOffset now)
    {
        var count = Math.Max(0, open);
        var age = count == 0 || oldestOpenedAt is not { } oldest
            ? 0
            : Math.Max(0, (now - oldest).TotalSeconds);
        Snapshots[applicationId] = new Snapshot(count, age);
    }
}
