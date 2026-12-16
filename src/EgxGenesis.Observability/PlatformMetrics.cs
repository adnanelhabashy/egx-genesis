using System.Diagnostics.Metrics;

namespace EgxGenesis.Observability;

/// <summary>The platform metrics #110's alerts read. Every series is published on the
/// <c>EgxGenesis.Platform</c> meter; the names are listed in docs/observability-metrics.md.</summary>
public static class PlatformMetrics
{
    public const string MeterName = "EgxGenesis.Platform";

    private static readonly Meter Meter = new(MeterName);
    private static long outboxBacklog;
    private static double outboxOldestAgeSeconds;
    private static double auditForwardLagSeconds;

    public static readonly Counter<long> ResumeFailures =
        Meter.CreateCounter<long>("egx.resume.failures", "{failure}", "Failed Workflow resume attempts.");
    public static readonly Counter<long> HostRefreshFailures =
        Meter.CreateCounter<long>("egx.host.refresh_failures", "{failure}", "Failed host Release refresh attempts.");
    public static readonly Counter<long> AuditChainBreaks =
        Meter.CreateCounter<long>("egx.audit.chain_breaks", "{break}", "Audit hash-chain breaks found.");
    public static readonly Counter<long> IdempotencyConflicts =
        Meter.CreateCounter<long>("egx.idempotency.conflicts", "{conflict}",
            "Idempotency-Key conflicts: key reused with a different payload or request still in progress.");

    private static readonly ObservableGauge<long> OutboxBacklog =
        Meter.CreateObservableGauge("egx.outbox.backlog", () => Volatile.Read(ref outboxBacklog),
            "{message}", "Pending or claimed outbox messages.");
    private static readonly ObservableGauge<double> OutboxOldestAge =
        Meter.CreateObservableGauge("egx.outbox.oldest_age_seconds",
            () => Volatile.Read(ref outboxOldestAgeSeconds),
            "s", "Age of the oldest pending or claimed outbox message.");
    private static readonly ObservableGauge<double> AuditForwardLag =
        Meter.CreateObservableGauge("egx.audit.forward_lag_seconds",
            () => Volatile.Read(ref auditForwardLagSeconds),
            "s", "Seconds between now and the last forwarded audit record's occurred_at.");

    /// <summary>Creates every instrument on the meter at host start, even before a worker
    /// pass first records a value.</summary>
    public static void Ensure()
    {
        _ = ResumeFailures;
        _ = HostRefreshFailures;
        _ = AuditChainBreaks;
        _ = IdempotencyConflicts;
        _ = OutboxBacklog;
        _ = OutboxOldestAge;
        _ = AuditForwardLag;
    }

    public static void SetOutboxBacklog(long messages, double oldestAgeSeconds)
    {
        Volatile.Write(ref outboxBacklog, Math.Max(0, messages));
        Volatile.Write(ref outboxOldestAgeSeconds, Math.Max(0, oldestAgeSeconds));
    }

    public static void SetAuditForwardLag(double seconds) =>
        Volatile.Write(ref auditForwardLagSeconds, double.IsFinite(seconds) ? Math.Max(0, seconds) : 0);
}
