using System.Collections;
using System.Diagnostics;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace EgxGenesis.Api.Tests;

public sealed record CollectedSpan(
    string Id,
    ActivityTraceId TraceId,
    ActivitySpanId SpanId,
    ActivitySpanId ParentSpanId,
    ActivityKind Kind,
    string Name,
    IReadOnlyDictionary<string, object?> Tags)
{
    public static CollectedSpan From(Activity activity) => new(
        activity.Id ?? "",
        activity.TraceId,
        activity.SpanId,
        activity.ParentSpanId,
        activity.Kind,
        activity.DisplayName,
        activity.TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value, StringComparer.Ordinal));
}

public sealed class SpanList : IReadOnlyList<CollectedSpan>
{
    private readonly List<CollectedSpan> spans = [];

    public int Count
    {
        get
        {
            lock (spans)
                return spans.Count;
        }
    }

    public CollectedSpan this[int index]
    {
        get
        {
            lock (spans)
                return spans[index];
        }
    }

    public void Add(CollectedSpan span)
    {
        lock (spans)
            spans.Add(span);
    }

    public void Clear()
    {
        lock (spans)
            spans.Clear();
    }

    public IEnumerator<CollectedSpan> GetEnumerator()
    {
        lock (spans)
            return spans.ToArray().AsEnumerable().GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed record CapturedLog(
    string Category, LogLevel Level, string Message, string? Exception,
    string ScopeText, IReadOnlyDictionary<string, object?> ScopeValues);

/// <summary>A log provider that keeps every log line and the scopes active on it. It
/// implements <see cref="ISupportExternalScope"/> so the platform's enrichment scopes are
/// visible exactly as an exporter would see them.</summary>
public sealed class LogCollector : ILoggerProvider, ISupportExternalScope
{
    private readonly List<CapturedLog> entries = [];
    private IExternalScopeProvider? scopeProvider;

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => this.scopeProvider = scopeProvider;

    public ILogger CreateLogger(string categoryName) => new CollectorLogger(categoryName, this);

    public void Dispose()
    {
    }

    public IReadOnlyList<CapturedLog> Entries
    {
        get
        {
            lock (entries)
                return entries.ToArray();
        }
    }

    public string AllText => string.Join("\n", Entries.Select(entry =>
        $"{entry.Category}|{entry.Level}|{entry.Message}|{entry.Exception}|{entry.ScopeText}"));

    public void Clear()
    {
        lock (entries)
            entries.Clear();
    }

    internal void Add(CapturedLog entry)
    {
        lock (entries)
            entries.Add(entry);
    }

    private void CollectScope(object? scope, (List<string> Text, Dictionary<string, object?> Values) state)
    {
        switch (scope)
        {
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                foreach (var pair in pairs)
                {
                    state.Values[pair.Key] = pair.Value;
                    state.Text.Add($"{pair.Key}={pair.Value}");
                }
                break;
            case IEnumerable<KeyValuePair<string, string>> pairs:
                foreach (var pair in pairs)
                {
                    state.Values[pair.Key] = pair.Value;
                    state.Text.Add($"{pair.Key}={pair.Value}");
                }
                break;
            default:
                state.Text.Add(scope?.ToString() ?? "");
                break;
        }
    }

    private sealed class CollectorLogger(string category, LogCollector owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            var text = new List<string>();
            if (owner.scopeProvider is not null)
            {
                var captured = (text, values);
                owner.scopeProvider.ForEachScope((scope, current) => owner.CollectScope(scope, current), captured);
            }
            owner.Add(new CapturedLog(category, logLevel, formatter(state, exception),
                exception?.ToString(), string.Join("; ", text), values));
        }
    }
}

internal sealed class SpanCollectorExporter(SpanList spans) : BaseExporter<Activity>
{
    public override ExportResult Export(in Batch<Activity> batch)
    {
        foreach (var activity in batch)
            spans.Add(CollectedSpan.From(activity));
        return ExportResult.Success;
    }
}

/// <summary>#186: the API host wired the way the worker is for Workflow resumes (its own
/// Elsa engine/store over a throwaway database), with an in-memory span exporter and log
/// collector. The host uses no OTLP exporter, so no collector is required.</summary>
public sealed class TelemetryHost : IAsyncLifetime
{
    private ThrowawayDatabase? database;
    private TelemetryApiFactory factory = null!;

    public SpanList Spans { get; } = new();
    public LogCollector Logs { get; } = new();
    public HttpClient Client { get; private set; } = null!;
    public IServiceProvider Services => factory.Services;
    public string AdminConnectionString => database!.AdminConnectionString;

    public string ConnectionStringFor(string module) =>
        ConnectionStringFor(DatabaseName(database!), module);

    public async Task InitializeAsync()
    {
        database = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(database.DeployConnectionString);
        await WorkerHost.MigrateWorkflowsAsync(
        [
            $"--Workflows:ConnectionString={database.AdminConnectionString}",
            "--Workflows:RuntimeRole=egx_workflows",
        ]);
        factory = new TelemetryApiFactory(DatabaseName(database), null, Spans, Logs);
        Client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://egx.test"),
        });
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        if (factory is not null)
            await factory.DisposeAsync();
        if (database is not null)
            await database.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
    }

    public Task EnqueueResumeAsync(SharedTablesFixture shared, string traceparent) =>
        EnqueueResumeAsync(traceparent);

    public async Task EnqueueResumeAsync(string traceparent)
    {
        var applicationId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(database!.AdminConnectionString);
        await connection.OpenAsync();
        await using (var task = new NpgsqlCommand(
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, name, state, workflow_instance_id, activity_id, activity_instance_id)
            VALUES ($1, $2, 'Telemetry resume', 'Completed',
                    'telemetry-instance', 'telemetry-activity', 'telemetry-execution')
            """, connection))
        {
            task.Parameters.AddWithValue(taskId);
            task.Parameters.AddWithValue(applicationId);
            await task.ExecuteNonQueryAsync();
        }
        await using (var outbox = new NpgsqlCommand(
            """
            INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome, traceparent)
            VALUES ($1, $2, 'Accept', $3)
            """, connection))
        {
            outbox.Parameters.AddWithValue(applicationId);
            outbox.Parameters.AddWithValue(taskId);
            outbox.Parameters.AddWithValue(traceparent);
            await outbox.ExecuteNonQueryAsync();
        }
    }

    public async Task ResumeOnceAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowResumeProcessor>().ReconcileAsync();
    }

    public WebApplicationFactory<Program> CreateFactoryWithEndpoint(string endpoint) =>
        new TelemetryApiFactory(DatabaseName(database!), endpoint, new SpanList(), new LogCollector());

    private static string DatabaseName(ThrowawayDatabase db) =>
        new NpgsqlConnectionStringBuilder(db.AdminConnectionString).Database!;

    private static string ConnectionStringFor(string databaseName, string module) =>
        new NpgsqlConnectionStringBuilder(ModuleSchemaFixture.ConnectionStringFor(module))
        {
            Database = databaseName,
        }.ConnectionString;

    private sealed class TelemetryApiFactory(
        string databaseName, string? otlpEndpoint, SpanList spans, LogCollector logs)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Authority"] = "http://127.0.0.1:9/realms/test",
                    ["Auth:ClientId"] = "test",
                    ["Auth:ClientSecret"] = "test",
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["Platform:Domain"] = "egx.test",
                    ["Platform:StudioUrl"] = "",
                    ["Platform:InternalToken"] = "test-internal",
                    ["OpenTelemetry:OtlpEndpoint"] = otlpEndpoint ?? "",
                    ["Access:ConnectionString"] = ConnectionStringFor(databaseName, "access"),
                    ["Applications:ConnectionString"] = ConnectionStringFor(databaseName, "applications"),
                    ["Applications:AppConnectionString"] = ConnectionStringFor(databaseName, "app"),
                    ["Records:ConnectionString"] = ConnectionStringFor(databaseName, "records"),
                    ["Workflows:ConnectionString"] = ConnectionStringFor(databaseName, "workflows"),
                    ["Audit:ConnectionString"] = ConnectionStringFor(databaseName, "audit"),
                    ["Audit:ReaderConnectionString"] = new NpgsqlConnectionStringBuilder(
                        AuditFixture.ReaderConnectionString) { Database = databaseName }.ConnectionString,
                    ["Integrations:ConnectionString"] = ConnectionStringFor(databaseName, "integrations"),
                    ["Integrations:OpenBao:Url"] = "http://127.0.0.1:8200",
                    ["Integrations:OpenBao:Token"] = "openbao-dev-only",
                });
            });
            builder.ConfigureTestServices(services =>
            {
                services.AddWorkflowEngine(ConnectionStringFor(databaseName, "workflows"));
                // Quartz's default shutdown wait is a minute; the test host has no jobs.
                services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));
                services.AddSingleton<ILoggerProvider>(logs);
                services.AddOpenTelemetry().WithTracing(tracing =>
                    tracing.AddProcessor(new SimpleActivityExportProcessor(new SpanCollectorExporter(spans))));
            });
        }
    }
}
