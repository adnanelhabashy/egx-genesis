using System.Diagnostics;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace EgxGenesis.Observability;

/// <summary>OTel traces, metrics and correlated log scopes for every host (ADR-0010, #186).
/// An empty <c>OpenTelemetry:OtlpEndpoint</c> registers no exporter, so the hosts run with
/// no collector; the OTLP gRPC exporter is batched and never blocks or throws a request.</summary>
public static class TelemetrySetup
{
    public const string WorkflowsActivitySourceName = "EgxGenesis.Workflows";
    private const string OtlpEndpointKey = "OpenTelemetry:OtlpEndpoint";

    public static IServiceCollection AddPlatformTelemetry(
        this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        AddLogScope(services);
        PlatformMetrics.Ensure();
        IncidentMetrics.Ensure();

        var configured = configuration[OtlpEndpointKey];
        var endpoint = string.IsNullOrWhiteSpace(configured) ? null : new Uri(configured, UriKind.Absolute);

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource("Npgsql", WorkflowsActivitySourceName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();
                if (endpoint is not null)
                    tracing.AddOtlpExporter(options =>
                    {
                        options.Endpoint = endpoint;
                        options.Protocol = OtlpExportProtocol.Grpc;
                        options.ExportProcessorType = ExportProcessorType.Batch;
                    });
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(PlatformMetrics.MeterName)
                    .AddRuntimeInstrumentation();
                if (endpoint is not null)
                    metrics.AddOtlpExporter(options =>
                    {
                        options.Endpoint = endpoint;
                        options.Protocol = OtlpExportProtocol.Grpc;
                    });
            });

        return services;
    }

    // The only log scope the platform adds: TraceId/SpanId of the current Activity and the
    // Application uuid when inside ApplicationScope (#220). No names, user ids, emails or IPs.
    private static void AddLogScope(IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(service => service.ServiceType == typeof(ILoggerFactory));
        if (descriptor is null || descriptor.ImplementationType != typeof(LoggerFactory))
            return;
        services.Remove(descriptor);
        services.AddSingleton<ILoggerFactory>(sp => new PlatformLoggerFactory(new LoggerFactory(
            sp.GetServices<ILoggerProvider>(),
            sp.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>())));
    }
}

internal sealed class PlatformLoggerFactory(LoggerFactory inner) : ILoggerFactory
{
    private volatile bool disposed;

    // Quartz keeps its LogProvider statically across hosts in one process; a disposed
    // host's stale reference must not throw when a later host starts.
    public ILogger CreateLogger(string categoryName) =>
        disposed ? NullLogger.Instance : new PlatformLogger(inner.CreateLogger(categoryName));

    public void AddProvider(ILoggerProvider provider)
    {
        if (!disposed)
            inner.AddProvider(provider);
    }

    public void Dispose()
    {
        disposed = true;
        inner.Dispose();
    }
}

internal sealed class PlatformLogger(ILogger inner) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
        inner.BeginScope(PlatformLogScope.Filter(state));

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!inner.IsEnabled(logLevel))
            return;
        var scope = PlatformLogScope.Current();
        if (scope.Count == 0)
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            return;
        }
        using (inner.BeginScope(scope))
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}

/// <summary>The scope values added to every log entry and the filter applied to callers'
/// own scope dictionaries (an ApplicationId is a uuid only, never an Application name).</summary>
internal static class PlatformLogScope
{
    public static Dictionary<string, object?> Current()
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (Activity.Current is { } activity)
        {
            values["TraceId"] = activity.TraceId.ToHexString();
            values["SpanId"] = activity.SpanId.ToHexString();
        }
        if (ApplicationId(ApplicationScope.Current?.ApplicationId) is { } applicationId)
            values["ApplicationId"] = applicationId;
        return values;
    }

    public static object Filter<TState>(TState state) where TState : notnull => state switch
    {
        IEnumerable<KeyValuePair<string, object?>> pairs => FilterPairs(pairs),
        IEnumerable<KeyValuePair<string, string>> pairs => FilterStringPairs(pairs),
        _ => state,
    };

    private static Dictionary<string, object?> FilterPairs(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, "ApplicationId", StringComparison.OrdinalIgnoreCase))
            {
                if (ApplicationId(pair.Value) is { } applicationId)
                    filtered[pair.Key] = applicationId;
                continue;
            }
            filtered[pair.Key] = pair.Value;
        }
        return filtered;
    }

    private static Dictionary<string, object?> FilterPairs(IEnumerable<KeyValuePair<string, string?>> pairs)
    {
        var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, "ApplicationId", StringComparison.OrdinalIgnoreCase))
            {
                if (ApplicationId(pair.Value) is { } applicationId)
                    filtered[pair.Key] = applicationId;
                continue;
            }
            filtered[pair.Key] = pair.Value;
        }
        return filtered;
    }

    private static Dictionary<string, object?> FilterStringPairs(IEnumerable<KeyValuePair<string, string>> pairs) =>
        FilterPairs(pairs.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));

    internal static string? ApplicationId(object? value) => value switch
    {
        Guid id when id != Guid.Empty => id.ToString("D"),
        string text when Guid.TryParse(text, out var id) && id != Guid.Empty => id.ToString("D"),
        _ => null,
    };
}
